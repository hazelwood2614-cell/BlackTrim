using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Text;
using System.Windows.Forms;
using ReaVideoTrim.Rendering;
using ReaVideoTrim.Timeline;

namespace ReaVideoTrim.Ui;

/// <summary>
/// Milestone C: the editing workspace.
///
/// Layout, top to bottom: application toolbar, then three resizable panes (media library | program
/// monitor | inspector) above the multitrack timeline, with a status bar underneath. Every edit goes
/// through <see cref="TimelineSession"/> into <see cref="TimelineEditor"/>; playback uses
/// <see cref="SequenceEvaluator"/>; export uses the Milestone B <see cref="SequenceExporter"/>. The
/// window owns no media or timeline maths of its own - it wires the proven engines to controls.
/// </summary>
public sealed class WorkspaceForm : Form
{
    private readonly TimelineSession _session;
    private readonly TimelinePreview _preview = new();
    private readonly TimelineCanvas _timeline;
    private readonly PreviewMonitor _monitor = new();
    private readonly System.Windows.Forms.Timer _clock = new() { Interval = 33 };
    private readonly Stopwatch _playWatch = new();

    private readonly ListBox _media = new();
    private readonly PictureBox _poster = new();
    private readonly Label _posterCaption = new();

    private readonly ToolStripStatusLabelHost _status = new();
    private readonly Label _titleLabel = new();
    private readonly Label _timecodeLabel = new();
    private readonly TextBox _txtStart = ValueBox();
    private readonly TextBox _txtIn = ValueBox();
    private readonly TextBox _txtDuration = ValueBox();
    private readonly Label _clipName = new();
    private readonly Label _clipMeta = new();
    private readonly Label _projectInfo = new();
    private readonly Label _historyInfo = new();
    private readonly MiniToggle _chkMuted = new("Mute track");
    private readonly MiniToggle _chkHidden = new("Hide track");
    private readonly Button _btnPlay = UiTheme.ToolButton("Play", "Play / pause (Space)", 66);
    private readonly Button _btnUndo = UiTheme.ToolButton("Undo", "Undo (Ctrl+Z)");
    private readonly Button _btnRedo = UiTheme.ToolButton("Redo", "Redo (Ctrl+Y)");
    private readonly Button _btnAddClip = UiTheme.ToolButton("Add to timeline", "Place the selected media at the playhead", 128);
    private readonly Button _btnSplit = UiTheme.ToolButton("Split", "Split the selected clip at the playhead (S)");
    private readonly Button _btnDelete = UiTheme.ToolButton("Delete", "Delete the selected clip (Del)");
    private readonly Button _btnExport = UiTheme.ToolButton("Export…", "Export the complete sequence to MP4");
    private readonly Button _btnSave = UiTheme.ToolButton("Save", "Save project (Ctrl+S)");
    private readonly Label _zoomLabel = new();

    private TableLayoutPanel _inspectorGrid = new();

    private string? _projectPath;
    private bool _dirty;
    private long _playheadUs;
    private bool _bindingInspector;
    private bool _syncingPlayhead;
    private bool _playing;
    private long _playOriginUs;
    private long _lastFrameMs = -1;
    private bool _busy;
    private CancellationTokenSource? _exportCts;
    private int _renderGeneration;
    private bool _renderInFlight;
    private bool _renderQueued;
    private string? RenderError;
    private string? _selectedAssetId;

    public WorkspaceForm(string? projectPath, IReadOnlyList<string> mediaToImport)
    {
        _session = new TimelineSession(LoadOrCreate(projectPath, out var loadedPath));
        _projectPath = loadedPath;
        _timeline = new TimelineCanvas(_session);

        BuildWindow();
        WireEvents();
        RefreshMedia();
        RefreshInspector();
        RefreshHeader();
        _timeline.FitToView();

        // The first frame is requested from Shown, not here: a render started before the window has a
        // handle could never hand its bitmap back, and the in-flight flag it set stayed set, so no
        // frame was ever decoded again and the monitor stayed black for the rest of the session.
        if (mediaToImport.Count > 0)
        {
            ImportPaths(mediaToImport);
        }

        UpdateTimecode();
        SetStatus(_projectPath is null
            ? "New project. Import media, then add clips to the timeline."
            : "Opened " + _projectPath, _projectPath is null ? StatusKind.Info : StatusKind.Ok);
    }

    /// <summary>Builds an empty two-video-track project, or opens the file if it exists.</summary>
    private static ProjectFile LoadOrCreate(string? path, out string? loadedPath)
    {
        loadedPath = null;
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            var load = ProjectStore.Load(path);
            if (load.Ok && load.Project is not null)
            {
                loadedPath = load.Path;
                return load.Project;
            }

            MessageBox.Show(load.Message ?? "The project could not be opened; starting a new one.",
                "REA Video Trim", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        else if (!string.IsNullOrWhiteSpace(path))
        {
            // A path that does not exist yet: the workspace creates the project there, so Ctrl+S has
            // somewhere to write instead of opening a dialog.
            loadedPath = Path.GetFullPath(path);
        }

        return NewProject(loadedPath is null ? "Untitled" : Path.GetFileNameWithoutExtension(loadedPath));
    }

    private static ProjectFile NewProject(string name)
    {
        var now = ProjectFile.NowUtcUs;
        return new ProjectFile
        {
            SchemaVersion = ProjectFile.CurrentSchemaVersion,
            Id = Guid.NewGuid().ToString("N"),
            Name = name,
            CreatedUtcUs = now,
            ModifiedUtcUs = now,
            Canvas = new CanvasSpec { Width = 1920, Height = 1080, FpsNum = 30, FpsDen = 1 },
            Assets = new List<MediaAsset>(),
            Tracks = new List<Track>
            {
                new() { Id = "t1", Name = "V1", Kind = "video", Index = 0 },
                new() { Id = "t2", Name = "V2", Kind = "video", Index = 1 },
            },
        };
    }

    private ProjectFile Project => _session.Project;

    private string? SelectedClipId => _timeline.SelectedClipId;

    // ------------------------------------------------------------------ layout

    private void BuildWindow()
    {
        SuspendLayout();

        Text = "REA Video Trim - Workspace";
        BackColor = UiTheme.Background;
        ForeColor = UiTheme.Text;
        Font = UiTheme.Body(9f);
        MinimumSize = new Size(1180, 720);
        Size = new Size(1460, 900);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;
        DoubleBuffered = true;

        var toolbar = BuildToolbar();
        var statusBar = BuildStatusBar();

        var body = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Horizontal,
            SplitterWidth = 6,
            BackColor = UiTheme.Border,
        };

        var upper = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Vertical,
            SplitterWidth = 6,
            BackColor = UiTheme.Border,
            FixedPanel = FixedPanel.Panel1,
        };

        var centreRight = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Vertical,
            SplitterWidth = 6,
            BackColor = UiTheme.Border,
            FixedPanel = FixedPanel.Panel2,
        };

        centreRight.Panel1.Controls.Add(BuildPreviewPane());
        centreRight.Panel2.Controls.Add(BuildInspectorPane());
        upper.Panel1.Controls.Add(BuildMediaPane());
        upper.Panel2.Controls.Add(centreRight);
        body.Panel1.Controls.Add(upper);
        body.Panel2.Controls.Add(BuildTimelinePane());

        Controls.Add(body);
        Controls.Add(toolbar);
        Controls.Add(statusBar);

        Shown += (_, _) =>
        {
            body.SplitterDistance = Math.Max(320, (int)(body.Height * 0.60));
            upper.SplitterDistance = 292;
            centreRight.SplitterDistance = Math.Max(240, centreRight.Width - 324);
            // Row height is re-applied once the list owns a handle: assigning it before the control
            // was created let WinForms re-derive it from the font, so 46 px rows were painted as ~25 px
            // and each row's two lines spilled into its neighbour.
            _media.ItemHeight = 46;
            _timeline.FitToView();
            UpdateZoomLabel();
            RequestFrame();
        };

        ResumeLayout(true);
    }

    private Control BuildToolbar()
    {
        var bar = new Panel { Dock = DockStyle.Top, Height = 48, BackColor = UiTheme.Panel, Padding = new Padding(12, 10, 12, 8) };
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, AutoSize = false, BackColor = UiTheme.Panel };

        flow.Controls.Add(Accent("REA"));
        flow.Controls.Add(_titleLabel);
        flow.Controls.Add(Separator());

        flow.Controls.Add(UiTheme.ToolButton("New", "New project (Ctrl+N)"));
        flow.Controls.Add(UiTheme.ToolButton("Open…", "Open a .reatl project (Ctrl+O)"));
        flow.Controls.Add(_btnSave);
        flow.Controls.Add(Separator());

        flow.Controls.Add(UiTheme.ToolButton("Import media…", "Add video files to the media library (Ctrl+I)"));
        flow.Controls.Add(Separator());

        flow.Controls.Add(_btnUndo);
        flow.Controls.Add(_btnRedo);
        flow.Controls.Add(Separator());

        flow.Controls.Add(_btnSplit);
        flow.Controls.Add(_btnDelete);
        flow.Controls.Add(Separator());

        flow.Controls.Add(_btnExport);

        _titleLabel.AutoSize = true;
        _titleLabel.ForeColor = UiTheme.TextDim;
        _titleLabel.Font = UiTheme.Body(9f);
        _titleLabel.Margin = new Padding(6, 7, 18, 0);
        _titleLabel.Text = "Untitled";

        bar.Controls.Add(flow);

        // Wire the buttons created inline (they have no field of their own).
        foreach (Control control in flow.Controls)
        {
            if (control is not Button button)
            {
                continue;
            }

            switch (button.Text)
            {
                case "New":
                    button.Click += (_, _) => NewProjectCommand();
                    break;
                case "Open…":
                    button.Click += (_, _) => OpenProjectCommand();
                    break;
                case "Import media…":
                    button.Click += (_, _) => ImportMediaCommand();
                    break;
            }
        }

        return bar;
    }

    /// <summary>
    /// A numeric field that stays dark. NumericUpDown draws its spin buttons with the system theme,
    /// which left two white stubs in the middle of the inspector.
    /// </summary>
    private static TextBox ValueBox() => new()
    {
        Width = 104,
        Font = UiTheme.Mono(8.5f),
        BackColor = UiTheme.PanelRaised,
        ForeColor = UiTheme.Text,
        BorderStyle = BorderStyle.FixedSingle,
        TextAlign = HorizontalAlignment.Right,
    };

    private static Label Accent(string text) => new()
    {
        Text = text,
        AutoSize = true,
        ForeColor = UiTheme.Accent,
        Font = UiTheme.Body(11f, FontStyle.Bold),
        Margin = new Padding(0, 3, 10, 0),
    };

    private static Panel Separator() => new() { Width = 1, Height = 22, BackColor = UiTheme.Border, Margin = new Padding(6, 3, 12, 0) };

    private Control BuildStatusBar()
    {
        var bar = new Panel { Dock = DockStyle.Bottom, Height = 26, BackColor = UiTheme.Background, Padding = new Padding(12, 0, 12, 0) };
        var left = new Label
        {
            AutoSize = false,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = UiTheme.TextDim,
            Font = UiTheme.Body(8.5f),
            Text = "ready",
        };

        var right = new Label
        {
            AutoSize = false,
            Dock = DockStyle.Right,
            Width = 430,
            TextAlign = ContentAlignment.MiddleRight,
            ForeColor = UiTheme.TextFaint,
            Font = UiTheme.Mono(8f),
        };

        bar.Controls.Add(left);
        bar.Controls.Add(right);
        _status.Attach(left, right);
        return bar;
    }

    private Control BuildMediaPane()
    {
        var pane = new Panel { Dock = DockStyle.Fill, BackColor = UiTheme.Panel, Padding = new Padding(12, 12, 12, 10) };

        var header = new Panel { Dock = DockStyle.Top, Height = 24 };
        header.Controls.Add(new Label
        {
            Text = "MEDIA LIBRARY",
            Dock = DockStyle.Left,
            AutoSize = false,
            Width = 160,
            ForeColor = UiTheme.TextFaint,
            Font = UiTheme.Body(8f, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft,
        });

        var posterHost = new Panel { Dock = DockStyle.Top, Height = 132, BackColor = UiTheme.PanelSunken, Padding = new Padding(0, 8, 0, 8) };
        _poster.Dock = DockStyle.Fill;
        _poster.BackColor = Color.Black;
        _poster.SizeMode = PictureBoxSizeMode.Zoom;
        _posterCaption.Dock = DockStyle.Bottom;
        _posterCaption.Height = 18;
        _posterCaption.ForeColor = UiTheme.TextFaint;
        _posterCaption.Font = UiTheme.Mono(7.5f);
        _posterCaption.TextAlign = ContentAlignment.MiddleCenter;
        _posterCaption.Text = "no media selected";
        posterHost.Controls.Add(_poster);
        posterHost.Controls.Add(_posterCaption);

        // Font before ItemHeight: assigning the font afterwards re-derives the row height from it and
        // silently collapsed 46 px rows into ~26 px, so the two text lines of each row overlapped.
        _media.Font = UiTheme.Body(9f);
        _media.Dock = DockStyle.Fill;
        _media.BackColor = UiTheme.PanelSunken;
        _media.ForeColor = UiTheme.Text;
        _media.BorderStyle = BorderStyle.None;
        _media.DrawMode = DrawMode.OwnerDrawFixed;
        _media.ItemHeight = 46;
        _media.IntegralHeight = false;

        var footer = new Panel { Dock = DockStyle.Bottom, Height = 36, Padding = new Padding(0, 8, 0, 0) };
        _btnAddClip.Dock = DockStyle.Fill;
        _btnAddClip.Height = 28;
        footer.Controls.Add(_btnAddClip);

        pane.Controls.Add(_media);
        pane.Controls.Add(footer);
        pane.Controls.Add(posterHost);
        pane.Controls.Add(header);
        return pane;
    }

    private Control BuildPreviewPane()
    {
        var pane = new Panel { Dock = DockStyle.Fill, BackColor = UiTheme.Panel, Padding = new Padding(12, 12, 12, 10) };

        var header = new Panel { Dock = DockStyle.Top, Height = 24 };
        header.Controls.Add(new Label
        {
            Text = "PROGRAM MONITOR",
            Dock = DockStyle.Left,
            AutoSize = false,
            Width = 190,
            ForeColor = UiTheme.TextFaint,
            Font = UiTheme.Body(8f, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft,
        });

        var canvasLabel = new Label
        {
            Dock = DockStyle.Right,
            AutoSize = false,
            Width = 220,
            TextAlign = ContentAlignment.MiddleRight,
            ForeColor = UiTheme.TextFaint,
            Font = UiTheme.Mono(8f),
            Name = "canvasLabel",
            Text = "1920x1080 30p",
        };
        header.Controls.Add(canvasLabel);

        _monitor.Dock = DockStyle.Fill;
        _monitor.CanvasAspect = Project.Canvas.Width / (double)Math.Max(1, Project.Canvas.Height);

        var transport = new Panel { Dock = DockStyle.Bottom, Height = 38, Padding = new Padding(0, 8, 0, 0) };
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, BackColor = UiTheme.Panel };

        var toStart = UiTheme.ToolButton("|<", "Go to the start (Home)", 34);
        var back = UiTheme.ToolButton("<", "Previous frame (Left)", 30);
        var forward = UiTheme.ToolButton(">", "Next frame (Right)", 30);
        var toEnd = UiTheme.ToolButton(">|", "Go to the end (End)", 34);

        toStart.Click += (_, _) => { StopPlayback(); SetPlayhead(0); };
        back.Click += (_, _) => { StopPlayback(); SetPlayhead(_playheadUs - Project.Canvas.FrameDurationUs); };
        forward.Click += (_, _) => { StopPlayback(); SetPlayhead(_playheadUs + Project.Canvas.FrameDurationUs); };
        toEnd.Click += (_, _) => { StopPlayback(); SetPlayhead(Project.DurationUs); };
        _btnPlay.Click += (_, _) => TogglePlay();

        _timecodeLabel.AutoSize = true;
        _timecodeLabel.ForeColor = UiTheme.Text;
        _timecodeLabel.Font = UiTheme.Mono(9f);
        _timecodeLabel.Margin = new Padding(12, 8, 0, 0);
        _timecodeLabel.Text = "00:00:00:00";

        flow.Controls.Add(toStart);
        flow.Controls.Add(back);
        flow.Controls.Add(_btnPlay);
        flow.Controls.Add(forward);
        flow.Controls.Add(toEnd);
        flow.Controls.Add(_timecodeLabel);
        transport.Controls.Add(flow);

        pane.Controls.Add(_monitor);
        pane.Controls.Add(transport);
        pane.Controls.Add(header);
        return pane;
    }

    private Control BuildInspectorPane()
    {
        var pane = new Panel { Dock = DockStyle.Fill, BackColor = UiTheme.Panel, Padding = new Padding(12, 12, 12, 10), AutoScroll = true };

        var header = new Label
        {
            Text = "INSPECTOR",
            Dock = DockStyle.Top,
            Height = 24,
            ForeColor = UiTheme.TextFaint,
            Font = UiTheme.Body(8f, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft,
        };

        _inspectorGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 2,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = UiTheme.Panel,
            Margin = new Padding(0),
            Padding = new Padding(0),
        };
        _inspectorGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 104));
        _inspectorGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        _clipName.AutoSize = false;
        _clipName.Height = 20;
        _clipName.Width = 190;
        _clipName.ForeColor = UiTheme.Text;
        _clipName.Font = UiTheme.Body(9f, FontStyle.Bold);
        _clipName.Text = "no clip selected";

        _clipMeta.AutoSize = false;
        _clipMeta.Height = 30;
        _clipMeta.Width = 178;
        _clipMeta.ForeColor = UiTheme.TextFaint;
        _clipMeta.Font = UiTheme.Mono(7.5f);
        _clipMeta.Text = "select a clip on the timeline";

        _projectInfo.AutoSize = false;
        _projectInfo.Height = 44;
        _projectInfo.Width = 178;
        _projectInfo.ForeColor = UiTheme.TextDim;
        _projectInfo.Font = UiTheme.Mono(7.5f);

        _historyInfo.AutoSize = false;
        _historyInfo.Height = 20;
        _historyInfo.Width = 178;
        _historyInfo.ForeColor = UiTheme.TextFaint;
        _historyInfo.Font = UiTheme.Mono(7.5f);

        foreach (var toggle in new[] { _chkMuted, _chkHidden })
        {
            toggle.Width = 178;
            toggle.Margin = new Padding(0, 2, 0, 2);
        }

        var apply = UiTheme.ToolButton("Apply clip changes", "Apply start, in-point and duration", 0);
        apply.Dock = DockStyle.Top;
        apply.Height = 28;
        apply.Click += (_, _) => ApplyInspector();

        AddRow("PROJECT", _projectInfo, heading: true);
        AddRow("History", _historyInfo);
        AddRow("CLIP", _clipName, heading: true);
        AddRow("Asset", _clipMeta);
        AddRow("Start (s)", _txtStart);
        AddRow("In (s)", _txtIn);
        AddRow("Length (s)", _txtDuration);
        AddRow(string.Empty, apply);
        AddRow("TRACK", null, heading: true);
        AddRow(string.Empty, _chkMuted);
        AddRow(string.Empty, _chkHidden);

        var stack = new Panel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
        stack.Controls.Add(_inspectorGrid);

        pane.Controls.Add(stack);
        pane.Controls.Add(header);
        return pane;
    }

    private void AddRow(string label, Control? control, bool heading = false)
    {
        var row = _inspectorGrid.RowCount;
        _inspectorGrid.RowCount = row + 1;
        _inspectorGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        if (heading)
        {
            var caption = new Label
            {
                Text = label,
                AutoSize = true,
                ForeColor = UiTheme.TextFaint,
                Font = UiTheme.Body(7.5f, FontStyle.Bold),
                Margin = new Padding(0, row == 0 ? 0 : 14, 0, 4),
            };
            _inspectorGrid.Controls.Add(caption, 0, row);
            if (control is not null)
            {
                control.Margin = new Padding(0, row == 0 ? 0 : 10, 0, 4);
                _inspectorGrid.Controls.Add(control, 1, row);
            }

            return;
        }

        var text = new Label
        {
            Text = label,
            AutoSize = true,
            ForeColor = UiTheme.TextDim,
            Font = UiTheme.Body(8.5f),
            Margin = new Padding(0, 6, 8, 0),
        };

        _inspectorGrid.Controls.Add(text, 0, row);
        if (control is not null)
        {
            control.Margin = new Padding(0, 3, 0, 3);
            _inspectorGrid.Controls.Add(control, 1, row);
        }
    }

    private Control BuildTimelinePane()
    {
        var pane = new Panel { Dock = DockStyle.Fill, BackColor = UiTheme.Panel };

        var strip = new Panel { Dock = DockStyle.Top, Height = 34, BackColor = UiTheme.Panel, Padding = new Padding(10, 5, 10, 2) };
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, BackColor = UiTheme.Panel };

        var addTrack = UiTheme.ToolButton("Add video track", "Add another video layer", 0);
        addTrack.Height = 24;
        addTrack.Click += (_, _) => AddVideoTrack();

        var fit = UiTheme.ToolButton("Fit", "Fit the sequence to the window (F)", 46);
        fit.Height = 24;
        fit.Click += (_, _) => { _timeline.FitToView(); UpdateZoomLabel(); };

        var snap = new CheckBox
        {
            Text = "Snap",
            Checked = true,
            AutoSize = true,
            ForeColor = UiTheme.TextDim,
            Margin = new Padding(10, 5, 10, 0),
        };
        snap.CheckedChanged += (_, _) => _timeline.SnapEnabled = snap.Checked;

        _zoomLabel.AutoSize = true;
        _zoomLabel.ForeColor = UiTheme.TextFaint;
        _zoomLabel.Font = UiTheme.Mono(8f);
        _zoomLabel.Margin = new Padding(6, 6, 0, 0);

        flow.Controls.Add(addTrack);
        flow.Controls.Add(fit);
        flow.Controls.Add(snap);
        flow.Controls.Add(_zoomLabel);
        strip.Controls.Add(flow);

        _timeline.Dock = DockStyle.Fill;

        pane.Controls.Add(_timeline);
        pane.Controls.Add(strip);
        return pane;
    }

    // ------------------------------------------------------------------ wiring

    private void WireEvents()
    {
        _timeline.PlayheadChanged += (_, _) =>
        {
            if (_syncingPlayhead)
            {
                return;
            }

            _playheadUs = _timeline.PlayheadUs;
            if (_playing)
            {
                StopPlayback();
            }

            UpdateTimecode();
            RequestFrame();
        };

        _timeline.SelectionChanged += (_, _) => RefreshInspector();
        _timeline.EditApplied += label =>
        {
            MarkDirty();
            _timeline.FitIfFollowing();
            RefreshInspector();
            RefreshHeader();
            UpdateZoomLabel();
            UpdateTimecode();
            RequestFrame();
            SetStatus(label + " applied", StatusKind.Ok);
        };
        _timeline.StatusMessage += message => SetStatus(message, StatusKind.Warn);

        _media.DrawItem += MediaDrawItem;
        _media.SelectedIndexChanged += (_, _) => SelectAssetFromList();
        _media.DoubleClick += (_, _) => AddSelectedAssetToTimeline();

        _btnAddClip.Click += (_, _) => AddSelectedAssetToTimeline();
        _btnSplit.Click += (_, _) => SplitAtPlayhead();
        _btnDelete.Click += (_, _) => DeleteSelectedClip();
        _btnUndo.Click += (_, _) => UndoCommand();
        _btnRedo.Click += (_, _) => RedoCommand();
        _btnSave.Click += (_, _) => SaveProject(saveAs: false);
        _btnExport.Click += async (_, _) => await ExportWithDialog();
        _chkMuted.CheckedChanged += (_, _) => ApplyTrackFlags();
        _chkHidden.CheckedChanged += (_, _) => ApplyTrackFlags();

        _clock.Tick += (_, _) => PlaybackTick();
        FormClosing += (_, _) => Shutdown();

        // While the view follows the sequence, a narrower window must re-fit instead of leaving the
        // end of the timeline off the right edge with no scrollbar to reach it.
        Resize += (_, _) =>
        {
            if (_timeline.AutoFit)
            {
                _timeline.FitToView();
            }

            UpdateZoomLabel();
            UpdateTimecode();
        };

        _timecodeLabel.Text = "00:00:00:00";
        UpdateZoomLabel();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        switch (keyData)
        {
            case Keys.Space:
                TogglePlay();
                return true;
            case Keys.S:
                SplitAtPlayhead();
                return true;
            case Keys.Delete:
                DeleteSelectedClip();
                return true;
            case Keys.Control | Keys.Z:
                UndoCommand();
                return true;
            case Keys.Control | Keys.Y:
            case Keys.Control | Keys.Shift | Keys.Z:
                RedoCommand();
                return true;
            case Keys.Control | Keys.S:
                SaveProject(saveAs: false);
                return true;
            case Keys.Control | Keys.Shift | Keys.S:
                SaveProject(saveAs: true);
                return true;
            case Keys.Control | Keys.O:
                OpenProjectCommand();
                return true;
            case Keys.Control | Keys.N:
                NewProjectCommand();
                return true;
            case Keys.Control | Keys.I:
                ImportMediaCommand();
                return true;
            case Keys.Home:
                StopPlayback();
                SetPlayhead(0);
                return true;
            case Keys.End:
                StopPlayback();
                SetPlayhead(Project.DurationUs);
                return true;
            case Keys.Left:
                StopPlayback();
                SetPlayhead(_playheadUs - Project.Canvas.FrameDurationUs);
                return true;
            case Keys.Right:
                StopPlayback();
                SetPlayhead(_playheadUs + Project.Canvas.FrameDurationUs);
                return true;
            case Keys.F:
                _timeline.FitToView();
                UpdateZoomLabel();
                return true;
        }

        return base.ProcessCmdKey(ref msg, keyData);
    }

    // ------------------------------------------------------------------ project commands

    private void NewProjectCommand()
    {
        StopPlayback();
        _session.Reset(NewProject("Untitled"));
        _projectPath = null;
        _dirty = false;
        _playheadUs = 0;
        _timeline.PlayheadUs = 0;
        _timeline.SelectClip(null);
        _timeline.FitToView();
        RefreshMedia();
        RefreshInspector();
        RefreshHeader();
        UpdateTimecode();
        RequestFrame();
        SetStatus("new project", StatusKind.Info);
    }

    private void OpenProjectCommand()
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
            SetStatus("open failed: " + (load.Message ?? "unknown error"), StatusKind.Error);
            return;
        }

        StopPlayback();
        _session.Reset(load.Project);
        _projectPath = load.Path;
        _dirty = false;
        _playheadUs = 0;
        _timeline.PlayheadUs = 0;
        _timeline.SelectClip(null);
        _timeline.FitToView();
        RefreshMedia();
        RefreshInspector();
        RefreshHeader();
        UpdateTimecode();
        RequestFrame();

        var warnings = load.Warnings.Count == 0 ? string.Empty : $" ({load.Warnings.Count} warning(s): {load.Warnings[0].Message})";
        SetStatus("opened " + Path.GetFileName(load.Path) + warnings, warnings.Length == 0 ? StatusKind.Ok : StatusKind.Warn);
    }

    private void SaveProject(bool saveAs)
    {
        var path = _projectPath;
        if (saveAs || path is null)
        {
            using var dialog = new SaveFileDialog
            {
                Title = "Save the timeline project",
                Filter = "Timeline project (*.reatl)|*.reatl",
                FileName = (Project.Name.Length == 0 ? "Untitled" : Project.Name) + ProjectStore.Extension,
                OverwritePrompt = true,
            };

            if (dialog.ShowDialog(this) != DialogResult.OK)
            {
                return;
            }

            path = dialog.FileName;
        }

        try
        {
            ProjectStore.Save(Project, path);
            _projectPath = Path.GetFullPath(path);
            _dirty = false;
            RefreshHeader();
            SetStatus("saved " + _projectPath, StatusKind.Ok);
        }
        catch (Exception ex)
        {
            SetStatus("save failed: " + ex.Message, StatusKind.Error);
        }
    }

    private void ImportMediaCommand()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Import media",
            Filter = "Video files|*.mp4;*.mov;*.mkv;*.avi;*.webm;*.m4v|All files (*.*)|*.*",
            Multiselect = true,
            CheckFileExists = true,
        };

        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        ImportPaths(dialog.FileNames);
    }

    /// <summary>Import through the engine's own asset rule, one history entry per file.</summary>
    private void ImportPaths(IEnumerable<string> paths)
    {
        var imported = 0;
        var failures = new List<string>();

        foreach (var path in paths)
        {
            try
            {
                var info = MediaProbe.Inspect(path);
                var asset = MediaAsset.FromMediaInfo("a" + Guid.NewGuid().ToString("N")[..8], info);
                var result = _session.Apply("Import media", project => TimelineEditor.AddAsset(project, asset));
                if (!result.Ok)
                {
                    failures.Add(Path.GetFileName(path) + ": " + (result.Error?.Message ?? "refused"));
                    continue;
                }

                imported++;
                SetStatus($"imported {Path.GetFileName(path)} — {info.Width}x{info.Height}, " +
                          $"{info.Duration.ToString("0.000", CultureInfo.InvariantCulture)} s" +
                          (info.HasAudio ? ", audio" : ", silent"), StatusKind.Ok);
            }
            catch (Exception ex)
            {
                failures.Add(Path.GetFileName(path) + ": " + ex.Message);
            }
        }

        if (imported > 0)
        {
            MarkDirty();
            RefreshMedia();
            RefreshInspector();
            RefreshHeader();
            if (_media.Items.Count > 0 && _media.SelectedIndex < 0)
            {
                _media.SelectedIndex = 0;
            }
        }

        if (failures.Count > 0)
        {
            SetStatus("import failed — " + string.Join("; ", failures), StatusKind.Error);
        }
    }

    private void AddVideoTrack()
    {
        var videoCount = Project.Tracks.Count(t => t.KindValue == TrackKind.Video);
        var track = new Track
        {
            Id = "t" + Guid.NewGuid().ToString("N")[..8],
            Name = "V" + (videoCount + 1),
            Kind = "video",
            Index = Project.Tracks.Count,
        };

        var result = _session.Apply("Add track", project => TimelineEditor.AddTrack(project, track));
        if (!result.Ok)
        {
            SetStatus(result.Error?.Message ?? "the track could not be added", StatusKind.Warn);
            return;
        }

        MarkDirty();
        _timeline.SelectTrack(track.Id);
        RefreshInspector();
        RefreshHeader();
        UpdateZoomLabel();
        UpdateTimecode();
        SetStatus("added " + track.Name, StatusKind.Ok);
    }

    // ------------------------------------------------------------------ clip commands

    private MediaAsset? SelectedAsset()
    {
        if (_selectedAssetId is null)
        {
            return null;
        }

        return Project.FindAsset(_selectedAssetId);
    }

    private void SelectAssetFromList()
    {
        if (_media.SelectedItem is not MediaAsset asset)
        {
            _selectedAssetId = null;
            _poster.Image?.Dispose();
            _poster.Image = null;
            _posterCaption.Text = "no media selected";
            return;
        }

        _selectedAssetId = asset.Id;
        _posterCaption.Text = asset.FileName;
        var path = asset.Path;
        var thumbWidth = Math.Max(120, _poster.Width);
        Task.Run(() =>
        {
            try
            {
                var info = MediaProbe.Inspect(path);
                return FrameSource.GrabFrame(info, Math.Min(0.5, Math.Max(0.05, info.Duration * 0.1)), thumbWidth);
            }
            catch
            {
                return null;
            }
        }).ContinueWith(task =>
        {
            if (IsDisposed || !IsHandleCreated)
            {
                task.Result?.Dispose();
                return;
            }

            BeginInvoke(() =>
            {
                if (!ReferenceEquals(_selectedAssetId, asset.Id))
                {
                    task.Result?.Dispose();
                    return;
                }

                _poster.Image?.Dispose();
                _poster.Image = task.Result;
            });
        }, TaskScheduler.Default);
    }

    private void AddSelectedAssetToTimeline()
    {
        var asset = SelectedAsset();
        if (asset is null)
        {
            SetStatus("select a clip in the media library first", StatusKind.Warn);
            return;
        }

        var track = Project.FindTrack(_timeline.SelectedTrackId)
                    ?? Project.Tracks.FirstOrDefault(t => t.KindValue == TrackKind.Video);
        if (track is null)
        {
            SetStatus("there is no video track to place the clip on", StatusKind.Warn);
            return;
        }

        var clip = new TimelineClip
        {
            Id = "c" + Guid.NewGuid().ToString("N")[..8],
            TrackId = track.Id,
            AssetId = asset.Id,
            Name = Path.GetFileNameWithoutExtension(asset.Path),
            TimelineStartUs = _playheadUs,
            SourceInUs = 0,
            SourceDurationUs = asset.DurationUs,
        };

        var result = _session.Apply("Add clip", project => TimelineEditor.AddClip(project, clip));
        if (!result.Ok)
        {
            // A clip already under the playhead is the common refusal; appending is what the user
            // meant and it is still the engine's decision, not a special case invented here.
            var appended = clip with { TimelineStartUs = track.EndUs };
            result = _session.Apply("Add clip", project => TimelineEditor.AddClip(project, appended));
            if (!result.Ok)
            {
                SetStatus("could not place the clip: " + (result.Error?.Message ?? "refused"), StatusKind.Error);
                return;
            }

            clip = appended;
            SetStatus($"placed '{clip.Name}' after the existing clips on {track.Name}", StatusKind.Warn);
        }
        else
        {
            SetStatus($"placed '{clip.Name}' on {track.Name} at {TimelineMath.FormatTimecode(clip.TimelineStartUs)}", StatusKind.Ok);
        }

        MarkDirty();
        _timeline.SelectClip(clip.Id);
        _timeline.SelectTrack(track.Id);
        _timeline.RefreshState();
        _timeline.FitIfFollowing();
        RefreshInspector();
        RefreshHeader();
        UpdateZoomLabel();
        UpdateTimecode();
        RequestFrame();
    }

    private void SplitAtPlayhead()
    {
        var clipId = SelectedClipId ?? ClipUnderPlayhead();
        if (clipId is null)
        {
            SetStatus("move the playhead inside a clip, or select one, to split it", StatusKind.Warn);
            return;
        }

        var result = _session.Apply("Split clip", project => TimelineEditor.SplitClip(project, clipId, _playheadUs));
        if (!result.Ok)
        {
            SetStatus("split refused: " + (result.Error?.Message ?? "unknown"), StatusKind.Warn);
            return;
        }

        MarkDirty();
        _timeline.SelectClip(result.CreatedClipId ?? clipId);
        _timeline.RefreshState();
        _timeline.FitIfFollowing();
        RefreshInspector();
        RefreshHeader();
        UpdateZoomLabel();
        UpdateTimecode();
        RequestFrame();
        SetStatus("split at " + TimelineMath.FormatTimecode(_playheadUs), StatusKind.Ok);
    }

    private string? ClipUnderPlayhead()
    {
        var track = Project.FindTrack(_timeline.SelectedTrackId) ?? Project.Tracks.FirstOrDefault();
        return track?.Clips.FirstOrDefault(c => _playheadUs > c.TimelineStartUs && _playheadUs < c.TimelineEndUs)?.Id;
    }

    private void DeleteSelectedClip()
    {
        var clipId = SelectedClipId;
        if (clipId is null)
        {
            SetStatus("no clip selected", StatusKind.Warn);
            return;
        }

        var result = _session.Apply("Delete clip", project => TimelineEditor.DeleteClip(project, clipId));
        if (!result.Ok)
        {
            SetStatus("delete refused: " + (result.Error?.Message ?? "unknown"), StatusKind.Warn);
            return;
        }

        MarkDirty();
        _timeline.SelectClip(null);
        _timeline.RefreshState();
        _timeline.FitIfFollowing();
        RefreshInspector();
        RefreshHeader();
        UpdateZoomLabel();
        UpdateTimecode();
        RequestFrame();
        SetStatus("clip deleted", StatusKind.Ok);
    }

    private void UndoCommand()
    {
        if (!_session.Undo(out var label))
        {
            SetStatus("nothing to undo", StatusKind.Warn);
            return;
        }

        MarkDirty();
        _timeline.RefreshState();
        _timeline.FitIfFollowing();
        RefreshMedia();
        RefreshInspector();
        RefreshHeader();
        UpdateZoomLabel();
        UpdateTimecode();
        RequestFrame();
        SetStatus("undid " + (label ?? "edit"), StatusKind.Ok);
    }

    private void RedoCommand()
    {
        if (!_session.Redo(out var label))
        {
            SetStatus("nothing to redo", StatusKind.Warn);
            return;
        }

        MarkDirty();
        _timeline.RefreshState();
        _timeline.FitIfFollowing();
        RefreshInspector();
        RefreshHeader();
        UpdateZoomLabel();
        UpdateTimecode();
        RequestFrame();
        SetStatus("redid " + (label ?? "edit"), StatusKind.Ok);
    }

    private void ApplyInspector()
    {
        var clipId = SelectedClipId;
        if (clipId is null)
        {
            return;
        }

        var clip = Project.FindClip(clipId)?.Clip;
        if (clip is null)
        {
            return;
        }

        if (!TrySeconds(_txtIn, out var targetIn, out var error) ||
            !TrySeconds(_txtStart, out var targetStart, out error) ||
            !TrySeconds(_txtDuration, out var targetDuration, out error))
        {
            SetStatus("cannot apply: " + error, StatusKind.Error);
            return;
        }

        // In-point first (it shifts the start), then the start, then duration: each step is the
        // engine's own operation, and a refusal stops the sequence with the project unchanged from
        // that point on.
        if (targetIn != clip.SourceInUs)
        {
            var result = _session.Apply("Set in point", project => TimelineEditor.TrimClipStart(project, clipId, targetIn));
            if (!result.Ok)
            {
                SetStatus("in point refused: " + (result.Error?.Message ?? "unknown"), StatusKind.Warn);
                return;
            }

            clip = Project.FindClip(clipId)!.Value.Clip;
        }

        if (targetStart != clip.TimelineStartUs)
        {
            var result = _session.Apply("Set clip start", project => TimelineEditor.MoveClip(project, clipId, targetStart));
            if (!result.Ok)
            {
                SetStatus("start refused: " + (result.Error?.Message ?? "unknown"), StatusKind.Warn);
                return;
            }

            clip = Project.FindClip(clipId)!.Value.Clip;
        }

        if (targetDuration > 0 && targetDuration != clip.SourceDurationUs)
        {
            var targetOut = clip.SourceInUs + targetDuration;
            var result = _session.Apply("Set duration", project => TimelineEditor.TrimClipEnd(project, clipId, targetOut));
            if (!result.Ok)
            {
                SetStatus("duration refused: " + (result.Error?.Message ?? "unknown"), StatusKind.Warn);
                return;
            }
        }

        MarkDirty();
        _timeline.SelectClip(clipId);
        _timeline.RefreshState();
        _timeline.FitIfFollowing();
        RefreshInspector();
        RefreshHeader();
        UpdateZoomLabel();
        UpdateTimecode();
        RequestFrame();
        SetStatus("clip updated", StatusKind.Ok);
    }

    private void ApplyTrackFlags()
    {
        if (_bindingInspector)
        {
            return;
        }

        var clipId = SelectedClipId;
        var found = clipId is null ? null : Project.FindClip(clipId);
        if (found is null)
        {
            return;
        }

        var trackId = found.Value.Track.Id;
        var muted = _chkMuted.Checked;
        var hidden = _chkHidden.Checked;
        var result = _session.Apply("Track flags", project => TimelineEditor.SetTrackFlags(project, trackId, muted, hidden));
        if (!result.Ok)
        {
            SetStatus("track change refused: " + (result.Error?.Message ?? "unknown"), StatusKind.Warn);
            return;
        }

        MarkDirty();
        _timeline.RefreshState();
        RefreshInspector();
        RequestFrame();
        SetStatus("track updated", StatusKind.Ok);
    }

    // ------------------------------------------------------------------ playback

    private void TogglePlay()
    {
        if (_playing)
        {
            StopPlayback();
            return;
        }

        if (Project.DurationUs <= 0)
        {
            SetStatus("the timeline is empty", StatusKind.Warn);
            return;
        }

        if (_playheadUs >= Project.DurationUs)
        {
            SetPlayhead(0);
        }

        _playing = true;
        _playOriginUs = _playheadUs;
        _lastFrameMs = -1;
        _playWatch.Restart();
        _clock.Start();
        _btnPlay.Text = "Pause";
        SetStatus("playing", StatusKind.Info);
    }

    private void PlaybackTick()
    {
        var target = _playOriginUs + _playWatch.ElapsedMilliseconds * 1000;
        if (target >= Project.DurationUs)
        {
            SetPlayhead(Project.DurationUs);
            StopPlayback();
            return;
        }

        _syncingPlayhead = true;
        _timeline.PlayheadUs = target;
        _syncingPlayhead = false;
        _playheadUs = target;
        UpdateTimecode();

        // Frames are decoded on demand; asking for one every ~80 ms keeps the monitor current
        // without queueing a decoder per timer tick.
        if (_playWatch.ElapsedMilliseconds - _lastFrameMs >= 80)
        {
            _lastFrameMs = _playWatch.ElapsedMilliseconds;
            RequestFrame();
        }
    }

    private void StopPlayback()
    {
        if (!_playing)
        {
            return;
        }

        _playing = false;
        _clock.Stop();
        _playWatch.Stop();
        _btnPlay.Text = "Play";
        SetStatus("paused at " + TimelineMath.FormatTimecode(_playheadUs), StatusKind.Info);
    }

    private void SetPlayhead(long us)
    {
        _playheadUs = Math.Clamp(us, 0, Math.Max(0, Project.DurationUs));
        _syncingPlayhead = true;
        _timeline.PlayheadUs = _playheadUs;
        _syncingPlayhead = false;
        UpdateTimecode();
        RequestFrame();
    }

    private void RequestFrame()
    {
        if (_busy)
        {
            return;
        }

        if (!IsHandleCreated)
        {
            _renderQueued = true;
            return;
        }

        if (_renderInFlight)
        {
            _renderQueued = true;
            return;
        }

        _renderInFlight = true;
        var generation = ++_renderGeneration;
        var project = Project;
        var at = _playheadUs;
        var overlay = _preview.Describe(project, at);

        Task.Run(() =>
        {
            // A decoder failure must not kill the continuation: without this the frame task faulted
            // and the monitor silently kept showing the previous state (or its placeholder) forever.
            try
            {
                return _preview.FrameAt(project, at);
            }
            catch (Exception ex)
            {
                RenderError = ex.Message;
                return null;
            }
        }).ContinueWith(task =>
        {
            if (IsDisposed || !IsHandleCreated)
            {
                SafeDispose(task.IsCompletedSuccessfully ? task.Result : null);
                _renderInFlight = false;
                _renderQueued = false;
                return;
            }

            BeginInvoke(() =>
            {
                _renderInFlight = false;
                var frame = task.IsCompletedSuccessfully ? task.Result : null;
                if (generation == _renderGeneration)
                {
                    _monitor.SetFrame(frame);
                }
                else
                {
                    SafeDispose(frame);
                }

                var error = RenderError;
                RenderError = null;
                _monitor.Overlay = error is null
                    ? TimelineMath.FormatTimecode(at) + "  " + overlay
                    : "render error: " + error;
                _monitor.Badge = overlay.StartsWith("gap", StringComparison.Ordinal) ? "GAP" : string.Empty;
                _monitor.BadgeColour = UiTheme.Warning;
                _monitor.Invalidate();

                if (error is not null)
                {
                    SetStatus("could not decode a preview frame: " + error, StatusKind.Warn);
                }

                if (_renderQueued)
                {
                    _renderQueued = false;
                    RequestFrame();
                }
            });
        }, TaskScheduler.Default);
    }

    private static void SafeDispose(Bitmap? frame) => frame?.Dispose();

    private void UpdateTimecode()
    {
        if (_timecodeLabel.IsDisposed)
        {
            return;
        }

        var total = PreviewMonitor.Timecode(Project.DurationUs, Project.Canvas.Fps);
        var now = PreviewMonitor.Timecode(_playheadUs, Project.Canvas.Fps);
        _timecodeLabel.Text = now + " / " + total;
        _monitor.Overlay = TimelineMath.FormatTimecode(_playheadUs) + "  " + _preview.Describe(Project, _playheadUs);
        _monitor.Invalidate();

        _status.Detail = string.Format(CultureInfo.InvariantCulture,
            "zoom {0:0} px/s   |   {1} clip(s)   |   {2:0.000} s   |   {3}",
            _timeline.PixelsPerSecond, Project.AllClips.Count(), TimelineMath.ToSeconds(Project.DurationUs),
            TimelineMath.FormatTimecode(_playheadUs));
    }

    private static bool TrySeconds(TextBox box, out long us, out string error)
    {
        error = string.Empty;
        var text = box.Text.Trim();
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0)
        {
            us = TimelineMath.FromSeconds(seconds);
            return true;
        }

        us = 0;
        error = $"'{text}' is not a time in seconds";
        return false;
    }

    private void UpdateZoomLabel() =>
        _zoomLabel.Text = string.Format(CultureInfo.InvariantCulture, "zoom {0:0} px/s · {1} clip(s)",
            _timeline.PixelsPerSecond, Project.AllClips.Count());

    // ------------------------------------------------------------------ refresh

    private void RefreshHeader()
    {
        var name = string.IsNullOrWhiteSpace(Project.Name) ? "Untitled" : Project.Name;
        _titleLabel.Text = (Path.GetFileName(_projectPath) ?? name) + (_dirty ? " *" : string.Empty);
        // The window title keeps a stable, ASCII prefix: UI Automation targets windows by name, so a
        // title that changed with the project name made automation miss the window it had just seen.
        Text = $"REA Video Trim - Workspace - {name}{(_dirty ? " *" : string.Empty)}";
        _projectInfo.Text = $"{Project.Canvas.Width}x{Project.Canvas.Height} @ {Project.Canvas.Fps:0.###}p\n" +
                            $"{TimelineMath.FormatTimecode(Project.DurationUs)}  ·  {Project.Tracks.Count} trk  ·  {Project.Assets.Count} media";
        _historyInfo.Text = $"undo {_session.History.UndoDepth}  ·  redo {_session.History.RedoDepth}";
        _btnUndo.Enabled = !_busy && _session.CanUndo;
        _btnRedo.Enabled = !_busy && _session.CanRedo;
        _btnSplit.Enabled = !_busy;
        _btnDelete.Enabled = !_busy && SelectedClipId is not null;
        _btnExport.Enabled = !_busy && Project.DurationUs > 0;
        _btnSave.Enabled = !_busy;
        _btnAddClip.Enabled = !_busy && _media.SelectedItem is MediaAsset;
    }

    private void RefreshMedia()
    {
        var previous = _selectedAssetId;
        _media.BeginUpdate();
        _media.Items.Clear();
        foreach (var asset in Project.Assets)
        {
            _media.Items.Add(asset);
        }

        _media.EndUpdate();

        _selectedAssetId = previous;
        if (previous is not null)
        {
            for (var i = 0; i < _media.Items.Count; i++)
            {
                if ((_media.Items[i] as MediaAsset)?.Id == previous)
                {
                    _media.SelectedIndex = i;
                    return;
                }
            }
        }

        // A freshly opened project has media but no selection, which left the poster blank and the
        // "add to timeline" button dead until the user clicked a row. Select the first asset.
        if (_media.Items.Count > 0)
        {
            _media.SelectedIndex = 0;
        }
    }

    private void MediaDrawItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _media.Items.Count)
        {
            return;
        }

        if (_media.Items[e.Index] is not MediaAsset asset)
        {
            return;
        }

        var selected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
        using var back = new SolidBrush(selected ? UiTheme.AccentDim : UiTheme.PanelSunken);
        e.Graphics.FillRectangle(back, e.Bounds);

        if (selected)
        {
            using var stripe = new SolidBrush(UiTheme.Accent);
            e.Graphics.FillRectangle(stripe, e.Bounds.X, e.Bounds.Y, 3, e.Bounds.Height);
        }

        var available = asset.Availability;
        var dotColour = available switch
        {
            MediaAvailability.Available => UiTheme.Ok,
            MediaAvailability.Missing => UiTheme.Error,
            MediaAvailability.Changed => UiTheme.Warning,
            _ => UiTheme.TextFaint,
        };

        using (var dot = new SolidBrush(dotColour))
        {
            e.Graphics.FillEllipse(dot, e.Bounds.X + 12, e.Bounds.Y + 17, 8, 8);
        }

        using (var nameFont = UiTheme.Body(8.5f, FontStyle.Bold))
        using (var nameBrush = new SolidBrush(UiTheme.Text))
        {
            TextRenderer.DrawText(e.Graphics, asset.FileName, nameFont,
                new Rectangle(e.Bounds.X + 28, e.Bounds.Y + 7, e.Bounds.Width - 34, 18), nameBrush.Color,
                TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        using var metaFont = UiTheme.Mono(7.5f);
        using var metaBrush = new SolidBrush(UiTheme.TextFaint);
        var meta = string.Format(CultureInfo.InvariantCulture, "{0}  ·  {1}x{2}  ·  {3}",
            TimelineMath.FormatTimecode(asset.DurationUs), asset.Width, asset.Height, asset.Fps.ToString("0.##", CultureInfo.InvariantCulture));
        TextRenderer.DrawText(e.Graphics, meta, metaFont,
            new Rectangle(e.Bounds.X + 28, e.Bounds.Y + 25, e.Bounds.Width - 34, 16), metaBrush.Color,
            TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
    }

    private void RefreshInspector()
    {
        _bindingInspector = true;
        try
        {
            var clipId = SelectedClipId;
            var found = clipId is null ? null : Project.FindClip(clipId);

            if (found is null)
            {
                _clipName.Text = "no clip selected";
                _clipName.ForeColor = UiTheme.TextDim;
                _clipMeta.Text = "select a clip on the timeline";
                _txtStart.Text = "-";
                _txtIn.Text = "-";
                _txtDuration.Text = "-";
                _txtStart.Enabled = false;
                _txtIn.Enabled = false;
                _txtDuration.Enabled = false;
                _chkMuted.Enabled = false;
                _chkHidden.Enabled = false;
                _chkMuted.Checked = false;
                _chkHidden.Checked = false;
                return;
            }

            var (track, clip) = found.Value;
            var asset = Project.FindAsset(clip.AssetId);
            _clipName.Text = string.IsNullOrWhiteSpace(clip.Name) ? clip.Id : clip.Name;
            _clipName.ForeColor = UiTheme.Text;
            _clipMeta.Text = $"{track.Name}  ·  {asset?.FileName ?? "missing media"}\n" +
                             $"in {TimelineMath.FormatTimecode(clip.SourceInUs)}  ·  end {TimelineMath.FormatTimecode(clip.TimelineEndUs)}";

            _txtStart.Enabled = true;
            _txtIn.Enabled = true;
            _txtDuration.Enabled = true;
            _txtStart.Text = Seconds(clip.TimelineStartUs);
            _txtIn.Text = Seconds(clip.SourceInUs);
            _txtDuration.Text = Seconds(clip.SourceDurationUs);

            _chkMuted.Enabled = true;
            _chkHidden.Enabled = true;
            _chkMuted.Checked = track.Muted;
            _chkHidden.Checked = track.Hidden;
        }
        finally
        {
            _bindingInspector = false;
            RefreshHeader();
        }
    }

    private static string Seconds(long us) =>
        TimelineMath.ToSeconds(us).ToString("0.000", CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ export

    private async Task ExportWithDialog()
    {
        if (Project.DurationUs <= 0)
        {
            SetStatus("nothing to export: the timeline is empty", StatusKind.Warn);
            return;
        }

        using var dialog = new SaveFileDialog
        {
            Title = "Export the complete sequence",
            Filter = "MP4 video (*.mp4)|*.mp4",
            FileName = (string.IsNullOrWhiteSpace(Project.Name) ? "sequence" : Project.Name) + ".mp4",
            OverwritePrompt = true,
        };

        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        await ExportTo(dialog.FileName);
    }

    private async Task ExportTo(string outputPath)
    {
        StopPlayback();
        SetBusy(true);
        var cts = new CancellationTokenSource();
        _exportCts = cts;

        var logDirectory = Path.Combine(AppContext.BaseDirectory, "logs");
        Directory.CreateDirectory(logDirectory);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var logPath = Path.Combine(logDirectory, "workspace-export-" + stamp + ".log");
        var lines = new List<string>();
        var linesGate = new object();

        var exporter = new SequenceExporter();
        exporter.ProgressChanged += fraction =>
        {
            var percent = (int)Math.Round(Math.Clamp(fraction, 0, 1) * 100);
            OnUi(() => SetStatus($"exporting {percent}%…", StatusKind.Info));
        };
        exporter.LogLine += line =>
        {
            lock (linesGate)
            {
                lines.Add(line);
            }
        };

        SetStatus("exporting " + Path.GetFileName(outputPath) + "…", StatusKind.Info);
        var project = Project;
        SequenceExportResult result;
        try
        {
            result = await Task.Run(() => exporter.Export(project, outputPath, new ExportRequest(), logPath, cts.Token));
        }
        catch (Exception ex)
        {
            result = new SequenceExportResult { Success = false, Error = ex.Message };
        }
        finally
        {
            lock (linesGate)
            {
                try
                {
                    File.WriteAllLines(logPath, lines);
                }
                catch
                {
                    // The report below still carries the outcome.
                }
            }

            _exportCts = null;
            cts.Dispose();
            SetBusy(false);
        }

        if (result.Success)
        {
            try
            {
                File.WriteAllText(Path.ChangeExtension(logPath, ".json"), result.ToJson());
            }
            catch
            {
                // A missing side-report does not change the export result.
            }

            SetStatus(string.Format(CultureInfo.InvariantCulture,
                "exported {0} frames, {1:0.000} s, {2}x{3}, {4:0.00} MiB -> {5}",
                result.TotalFrames, result.ActualDurationSeconds, result.Width, result.Height,
                result.OutputBytes / 1024.0 / 1024.0, result.OutputPath), StatusKind.Ok);
        }
        else
        {
            SetStatus("export failed: " + result.Error, StatusKind.Error);
        }

        RefreshHeader();
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        UseWaitCursor = busy;
        foreach (Control control in Controls)
        {
            control.Enabled = !busy;
        }

        if (!busy)
        {
            RefreshHeader();
        }
    }

    // ------------------------------------------------------------------ status and shutdown

    private void MarkDirty()
    {
        _dirty = true;
        RefreshHeader();
    }

    private void SetStatus(string message, StatusKind kind)
    {
        _status.Message = message;
        _status.Kind = kind;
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
            // The window is closing.
        }
    }

    private void Shutdown()
    {
        StopPlayback();
        _clock.Stop();
        _exportCts?.Cancel();
        _preview.Dispose();
        _poster.Image?.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _clock.Dispose();
        }

        base.Dispose(disposing);
    }

    private enum StatusKind
    {
        Info,
        Ok,
        Warn,
        Error,
    }

    /// <summary>Two labels, one message and one detail line, kept together so colours stay consistent.</summary>
    private sealed class ToolStripStatusLabelHost
    {
        private Label? _message;
        private Label? _detail;

        public string Message
        {
            set
            {
                if (_message is null)
                {
                    return;
                }

                _message.Text = value;
                _message.ForeColor = Kind switch
                {
                    StatusKind.Ok => UiTheme.Ok,
                    StatusKind.Warn => UiTheme.Warning,
                    StatusKind.Error => UiTheme.Error,
                    _ => UiTheme.TextDim,
                };
            }
        }

        public string Detail
        {
            set
            {
                if (_detail is not null)
                {
                    _detail.Text = value;
                }
            }
        }

        public StatusKind Kind { get; set; } = StatusKind.Info;

        public void Attach(Label message, Label detail)
        {
            _message = message;
            _detail = detail;
        }
    }
}
