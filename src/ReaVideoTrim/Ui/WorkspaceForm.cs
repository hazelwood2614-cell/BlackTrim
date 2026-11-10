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
    private enum MediaFilter { All, Video, Audio }

    private readonly TimelineSession _session;
    private readonly TimelinePreview _preview = new();
    private readonly TimelineCanvas _timeline;
    private readonly PreviewMonitor _monitor = new();
    // Half a frame, not a whole one. WinForms timers fire on the system tick (about 15.6 ms here), so a
    // 33 ms interval lands late often enough to miss the frame that was due - measured as 59 dropped
    // frames in 7 s of playback. Asking twice per frame costs a lock and a timestamp comparison when
    // there is nothing new, and lets a frame be shown as soon as it is due instead of at the next tick.
    private readonly System.Windows.Forms.Timer _clock = new() { Interval = 16 };
    private readonly System.Windows.Forms.Timer _autosaveClock = new() { Interval = 120_000 };
    private readonly Stopwatch _playWatch = new();

    private readonly ListBox _media = new();
    private readonly PictureBox _poster = new();
    private readonly Label _posterCaption = new();
    private readonly Label _mediaEmptyState = new();
    private readonly TimelineThumbnailCache _mediaThumbnailCache = new();
    private readonly MediaPipelineService _mediaPipeline = new();

    private readonly ToolStripStatusLabelHost _status = new();
    private readonly Label _titleLabel = new();
    private readonly Label _timecodeLabel = new();
    private readonly TextBox _txtStart = ValueBox();
    private readonly TextBox _txtIn = ValueBox();
    private readonly TextBox _txtDuration = ValueBox();
    private readonly TextBox _txtSpeed = ValueBox();
    private readonly TextBox _txtFadeIn = ValueBox();
    private readonly TextBox _txtFadeOut = ValueBox();
    private readonly TextBox _txtScale = ValueBox();
    private readonly TextBox _txtOpacity = ValueBox();
    private readonly TextBox _txtRotation = ValueBox();
    private readonly System.Windows.Forms.Timer _transformDebounce = new() { Interval = 300 };
    private readonly System.Windows.Forms.Timer _audioDebounce = new() { Interval = 300 };
    private readonly TrackBar _volumeSlider = new() { Minimum = 0, Maximum = 400, TickFrequency = 100, SmallChange = 1, LargeChange = 25 };
    private readonly TrackBar _panSlider = new() { Minimum = -100, Maximum = 100, TickFrequency = 50, SmallChange = 1, LargeChange = 10 };
    private readonly Label _volumeValue = new();
    private readonly Label _panValue = new();
    private readonly Label _clipName = new();
    private readonly Label _clipMeta = new();
    private readonly Label _projectInfo = new();
    private readonly Label _historyInfo = new();
    private Button? _mediaAllFilter;
    private Button? _mediaVideoFilter;
    private Button? _mediaAudioFilter;
    private readonly MiniToggle _chkMuted = new("Mute track");
    private readonly MiniToggle _chkHidden = new("Hide track");
    private readonly Button _btnPlay = UiTheme.ToolButton("Play", "Play / pause (Space)", 66);
    private readonly Button _btnUndo = UiTheme.ToolButton("↶  Undo", "Undo (Ctrl+Z)", 76);
    private readonly Button _btnRedo = UiTheme.ToolButton("↷  Redo", "Redo (Ctrl+Y)", 76);
    private readonly Button _btnAddClip = UiTheme.ToolButton("Add to timeline", "Place the selected media at the playhead", 128);
    private readonly Button _btnSplit = UiTheme.ToolButton("Split", "Split selected clips, or all clips at the playhead (S)");
    private readonly Button _btnDelete = UiTheme.ToolButton("Delete", "Delete the selected clip (Del)");
    private readonly Button _btnExport = UiTheme.ToolButton("Export…", "Export the complete sequence to MP4");
    private readonly Button _btnApply = UiTheme.ToolButton("Apply clip changes", "Apply start, in-point and duration");
    private readonly Button _btnSave = UiTheme.ToolButton("Save", "Save project (Ctrl+S)");
    private readonly Label _zoomLabel = new();
    private readonly HScrollBar _timelineScroll = new();
    private readonly VScrollBar _timelineVerticalScroll = new();
    private bool _syncingTimelineScroll;

    // Preview audio: mixed by the export graph, played by the sound card, and used as the playback
    // clock while it is running so the picture cannot drift from the sound.
    private readonly AudioPlayer _audio = new();
    private readonly CancellationTokenSource _audioCts = new();
    private readonly string _audioPath =
        Path.Combine(Path.GetTempPath(), $"rea-preview-audio-{Environment.ProcessId}.wav");
    private bool _audioDirty = true;
    private bool _audioPreparing;
    private bool _audioClock;
    private string _audioNote = string.Empty;

    private TableLayoutPanel _inspectorGrid = new();

    private string? _projectPath;
    private WorkspaceState? _loadedWorkspaceState;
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

    /// <summary>Milliseconds the last composed frame took, reported in the status line.</summary>
    private double LastFrameMs { get; set; }

    private int _playedFrames;
    private double _playStartedMs;

    /// <summary>
    /// Playback runs through one graph process rather than a decode per layer per frame. Null means the
    /// live graph could not start (a project the graph refuses, or no ffmpeg) and the monitor falls back
    /// to compositing still frames, which is slower but always works.
    /// </summary>
    private LivePreview? _live;
    private string _liveNote = string.Empty;
    private string? _selectedAssetId;
    private MediaFilter _mediaFilter = MediaFilter.All;
    private string _lastTimecodeText = string.Empty;
    private string _lastViewDetail = string.Empty;

    public WorkspaceForm(string? projectPath, IReadOnlyList<string> mediaToImport)
    {
        _session = new TimelineSession(LoadOrCreate(projectPath, out var loadedPath, out _loadedWorkspaceState));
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
            Shown += async (_, _) => await ImportPathsAsync(mediaToImport);
        }

        UpdateTimecode();
        SetStatus(_projectPath is null
            ? "New project. Import media, then add clips to the timeline."
            : "Opened " + _projectPath, _projectPath is null ? StatusKind.Info : StatusKind.Ok);
    }

    /// <summary>Builds an empty two-video-track project, or opens the file if it exists.</summary>
    private static ProjectFile LoadOrCreate(string? path, out string? loadedPath, out WorkspaceState? workspaceState)
    {
        loadedPath = null;
        workspaceState = null;
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            if (Path.GetExtension(path).Equals(ProjectSerialization.Extension, StringComparison.OrdinalIgnoreCase))
            {
                var portable = ProjectSerialization.Load(path);
                if (portable.Ok && portable.Project is not null)
                {
                    loadedPath = portable.Path;
                    workspaceState = portable.Workspace;
                    return portable.Project;
                }

                MessageBox.Show(portable.Message ?? "The project could not be opened; starting a new one.",
                    "REA Video Trim", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return NewProject("Untitled");
            }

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

        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "REA Video Trim - Workspace";
        BackColor = UiTheme.Background;
        ForeColor = UiTheme.Text;
        Font = UiTheme.Body(9f);
        MinimumSize = new Size(1100, 680);
        Size = new Size(1460, 820);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;
        DoubleBuffered = true;

        var toolbar = BuildToolbar();
        var menu = BuildMenu();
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
        Controls.Add(menu);
        Controls.Add(statusBar);

        Shown += (_, _) =>
        {
            body.Panel1MinSize = LogicalToDeviceUnits(260);
            body.Panel2MinSize = LogicalToDeviceUnits(170);
            upper.Panel1MinSize = LogicalToDeviceUnits(200);
            upper.Panel2MinSize = LogicalToDeviceUnits(650);
            centreRight.Panel1MinSize = LogicalToDeviceUnits(350);
            centreRight.Panel2MinSize = LogicalToDeviceUnits(280);
            body.SplitterDistance = Math.Max(body.Panel1MinSize, (int)(body.Height * 0.62));
            upper.SplitterDistance = LogicalToDeviceUnits(300);
            centreRight.SplitterDistance = Math.Max(centreRight.Panel1MinSize, centreRight.Width - LogicalToDeviceUnits(300));
            // Row height is re-applied once the list owns a handle: assigning it before the control
            // was created let WinForms re-derive it from the font, so 46 px rows were painted as ~25 px
            // and each row's two lines spilled into its neighbour.
            _media.ItemHeight = LogicalToDeviceUnits(46);
            _timeline.FitToView();
            if (_loadedWorkspaceState is not null)
            {
                _timeline.RestoreView(_loadedWorkspaceState.PixelsPerSecond, _loadedWorkspaceState.ScrollUs);
                SetPlayhead(_loadedWorkspaceState.PlayheadUs);
                _loadedWorkspaceState = null;
            }
            CheckForRecoverySnapshot();
            UpdateZoomLabel();
            RequestFrame();
        };

        ResumeLayout(true);
    }

    private Control BuildToolbar()
    {
        var bar = new Panel { Dock = DockStyle.Top, Height = 58, BackColor = UiTheme.Background, Padding = new Padding(14, 10, 14, 8) };
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, AutoScroll = true, AutoSize = false, BackColor = UiTheme.Background };

        // Brand mark
        flow.Controls.Add(Accent("REA / STUDIO"));
        flow.Controls.Add(_titleLabel);
        flow.Controls.Add(UiTheme.VSep());

        // File group
        var btnNew  = UiTheme.ToolButton("New",    "New project (Ctrl+N)");
        var btnOpen = UiTheme.ToolButton("Open…",  "Open a .reaproj or .reatl project (Ctrl+O)");
        flow.Controls.Add(btnNew);
        flow.Controls.Add(btnOpen);
        flow.Controls.Add(_btnSave);
        flow.Controls.Add(UiTheme.VSep());

        // Media group
        var btnImport = UiTheme.ToolButton("Import media…", "Add video files to the media library (Ctrl+I)");
        flow.Controls.Add(btnImport);
        flow.Controls.Add(UiTheme.VSep());

        // Edit group
        flow.Controls.Add(_btnUndo);
        flow.Controls.Add(_btnRedo);
        flow.Controls.Add(UiTheme.VSep());

        // Clip group
        flow.Controls.Add(_btnSplit);
        flow.Controls.Add(_btnDelete);
        flow.Controls.Add(UiTheme.VSep());

        // Export
        _btnExport.BackColor = UiTheme.AccentDim;
        flow.Controls.Add(_btnExport);

        _titleLabel.AutoSize = false;
        _titleLabel.AutoEllipsis = true;
        _titleLabel.Size = new Size(144, 24);
        _titleLabel.ForeColor = UiTheme.TextDim;
        _titleLabel.Font = UiTheme.Body(9f);
        _titleLabel.Margin = new Padding(4, 5, 14, 0);
        _titleLabel.Text = "Untitled";

        bar.Controls.Add(flow);

        btnNew.Click    += (_, _) => NewProjectCommand();
        btnOpen.Click   += (_, _) => OpenProjectCommand();
        btnImport.Click += (_, _) => ImportMediaCommand();

        return bar;
    }

    private MenuStrip BuildMenu()
    {
        var menu = new MenuStrip { Dock = DockStyle.Top, BackColor = UiTheme.Background, ForeColor = UiTheme.Text };
        var file = new ToolStripMenuItem("File");
        var create = new ToolStripMenuItem("New", null, (_, _) => NewProjectCommand()) { ShortcutKeys = Keys.Control | Keys.N };
        var open = new ToolStripMenuItem("Open…", null, (_, _) => OpenProjectCommand()) { ShortcutKeys = Keys.Control | Keys.O };
        var save = new ToolStripMenuItem("Save", null, (_, _) => SaveProject(saveAs: false)) { ShortcutKeys = Keys.Control | Keys.S };
        var saveAs = new ToolStripMenuItem("Save As…", null, (_, _) => SaveProject(saveAs: true)) { ShortcutKeys = Keys.Control | Keys.Shift | Keys.S };
        file.DropDownItems.AddRange(new ToolStripItem[] { create, open, new ToolStripSeparator(), save, saveAs });
        menu.Items.Add(file);
        return menu;
    }

    /// <summary>
    /// A numeric field that stays dark. NumericUpDown draws its spin buttons with the system theme,
    /// which left two white stubs in the middle of the inspector.
    /// </summary>
    private static TextBox ValueBox() => new()
    {
        Width = 126,
        Height = 27,
        Font = UiTheme.Mono(9.5f),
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
        Margin = new Padding(0, 3, 8, 0),
    };

    private static Panel Separator() => new() { Width = 1, Height = 20, BackColor = UiTheme.Separator, Margin = new Padding(4, 4, 8, 0) };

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
        var pane = new Panel { Dock = DockStyle.Fill, BackColor = UiTheme.Panel, Padding = new Padding(10, 10, 10, 8) };

        // Section header
        var header = new Panel { Dock = DockStyle.Top, Height = 58, BackColor = UiTheme.Panel };
        var headerLabel = new Label
        {
            Text = "MEDIA LIBRARY",
            Dock = DockStyle.Top,
            Height = 25,
            ForeColor = UiTheme.TextHeading,
            Font = UiTheme.Body(8.5f, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft,
        };
        header.Controls.Add(headerLabel);

        var filterBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            WrapContents = false,
            BackColor = UiTheme.Panel,
            Padding = new Padding(0, 1, 0, 0),
        };
        var all = UiTheme.SmallButton("All", "Show video and audio media", 34);
        var video = UiTheme.SmallButton("Video", "Show video media", 48);
        var audio = UiTheme.SmallButton("Audio", "Show audio media", 48);
        _mediaAllFilter = all;
        _mediaVideoFilter = video;
        _mediaAudioFilter = audio;
        all.Click += (_, _) => SetMediaFilter(MediaFilter.All);
        video.Click += (_, _) => SetMediaFilter(MediaFilter.Video);
        audio.Click += (_, _) => SetMediaFilter(MediaFilter.Audio);
        filterBar.Controls.Add(all);
        filterBar.Controls.Add(video);
        filterBar.Controls.Add(audio);
        header.Controls.Add(filterBar);
        SetMediaFilter(MediaFilter.All);

        // Thumbnail / poster
        var posterHost = new Panel { Dock = DockStyle.Top, Height = 122, BackColor = UiTheme.PanelSunken, Padding = new Padding(0, 6, 0, 6) };
        _poster.Dock = DockStyle.Fill;
        _poster.BackColor = Color.Black;
        _poster.SizeMode = PictureBoxSizeMode.Zoom;
        _posterCaption.Dock = DockStyle.Bottom;
        _posterCaption.Height = 16;
        _posterCaption.ForeColor = UiTheme.TextFaint;
        _posterCaption.Font = UiTheme.Mono(7f);
        _posterCaption.TextAlign = ContentAlignment.MiddleCenter;
        _posterCaption.Text = "no media selected";
        posterHost.Controls.Add(_poster);
        posterHost.Controls.Add(_posterCaption);

        _mediaEmptyState.Dock = DockStyle.Fill;
        _mediaEmptyState.BackColor = UiTheme.PanelSunken;
        _mediaEmptyState.ForeColor = UiTheme.TextDim;
        _mediaEmptyState.Font = UiTheme.Body(8.5f);
        _mediaEmptyState.TextAlign = ContentAlignment.MiddleCenter;
        _mediaEmptyState.Text = "No media imported\nUse Import media… to begin";
        _mediaEmptyState.Visible = false;

        // Media list
        _media.Font = UiTheme.Body(9f);
        _media.Dock = DockStyle.Fill;
        _media.BackColor = UiTheme.PanelSunken;
        _media.ForeColor = UiTheme.Text;
        _media.BorderStyle = BorderStyle.None;
        _media.DrawMode = DrawMode.OwnerDrawFixed;
        _media.ItemHeight = 46;
        _media.IntegralHeight = false;

        // "Add to timeline" footer button — full width, compact
        var footer = new Panel { Dock = DockStyle.Bottom, Height = 34, Padding = new Padding(0, 6, 0, 0), BackColor = UiTheme.Panel };
        _btnAddClip.Dock = DockStyle.Fill;
        footer.Controls.Add(_btnAddClip);

        var mediaHost = new Panel { Dock = DockStyle.Fill, BackColor = UiTheme.PanelSunken };
        mediaHost.Controls.Add(_media);
        mediaHost.Controls.Add(_mediaEmptyState);
        pane.Controls.Add(mediaHost);
        pane.Controls.Add(footer);
        pane.Controls.Add(posterHost);
        pane.Controls.Add(header);

        var shell = new Panel { Dock = DockStyle.Fill, BackColor = UiTheme.Background };
        var rail = new FlowLayoutPanel
        {
            Dock = DockStyle.Left,
            Width = 70,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            BackColor = UiTheme.Background,
            Padding = new Padding(6, 8, 4, 8),
        };
        var railTitle = new Label
        {
            Text = "TOOLS",
            AutoSize = false,
            Width = 60,
            Height = 22,
            ForeColor = UiTheme.TextFaint,
            Font = UiTheme.Body(7f, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleCenter,
        };
        var railMedia = UiTheme.ToolButton("Media", "Show all media", 60);
        var railVideo = UiTheme.ToolButton("Video", "Show video media", 60);
        var railAudio = UiTheme.ToolButton("Audio", "Show audio media", 60);
        railMedia.Click += (_, _) => SetMediaFilter(MediaFilter.All);
        railVideo.Click += (_, _) => SetMediaFilter(MediaFilter.Video);
        railAudio.Click += (_, _) => SetMediaFilter(MediaFilter.Audio);
        rail.Controls.Add(railTitle);
        rail.Controls.Add(railMedia);
        rail.Controls.Add(railVideo);
        rail.Controls.Add(railAudio);

        shell.Controls.Add(pane);
        shell.Controls.Add(rail);
        return shell;
    }

    private Control BuildPreviewPane()
    {
        var pane = new Panel { Dock = DockStyle.Fill, BackColor = UiTheme.Panel, Padding = new Padding(10, 10, 10, 8) };

        // Section header row: label left, canvas-spec label right.
        var header = new Panel { Dock = DockStyle.Top, Height = 24, BackColor = UiTheme.Panel };
        header.Controls.Add(new Label
        {
            Text = "PROGRAM MONITOR",
            Dock = DockStyle.Left,
            AutoSize = false,
            Width = 160,
            ForeColor = UiTheme.TextHeading,
            Font = UiTheme.Body(8.5f, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft,
        });
        var canvasLabel = new Label
        {
            Dock = DockStyle.Right,
            AutoSize = false,
            Width = 140,
            TextAlign = ContentAlignment.MiddleRight,
            ForeColor = UiTheme.TextFaint,
            Font = UiTheme.Mono(7.5f),
            Name = "canvasLabel",
            Text = "1920×1080  30p",
        };
        header.Controls.Add(canvasLabel);

        _monitor.Dock = DockStyle.Fill;
        _monitor.CanvasAspect = Project.Canvas.Width / (double)Math.Max(1, Project.Canvas.Height);

        // Separate rows keep navigation and timecode visible at the minimum monitor width.
        var transport = new Panel { Dock = DockStyle.Bottom, Height = 64, BackColor = UiTheme.Panel };
        var flow = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 32,
            WrapContents = false,
            BackColor = UiTheme.Panel,
            FlowDirection = FlowDirection.LeftToRight,
        };

        var toStart  = UiTheme.ToolButton("|<", "Go to the start (Home)", 32);
        var back     = UiTheme.ToolButton("‹",  "Previous frame (Left)",  28);
        var forward  = UiTheme.ToolButton("›",  "Next frame (Right)",     28);
        var toEnd    = UiTheme.ToolButton(">|", "Go to the end (End)",    32);

        // Play button: slightly wider and differentiated colour when active.
        _btnPlay.MinimumSize = new Size(72, 28);
        _btnPlay.Margin = new Padding(2, 0, 2, 0);

        toStart.Click  += (_, _) => { StopPlayback(); SetPlayhead(0); };
        back.Click     += (_, _) => { StopPlayback(); SetPlayhead(_playheadUs - Project.Canvas.FrameDurationUs); };
        forward.Click  += (_, _) => { StopPlayback(); SetPlayhead(_playheadUs + Project.Canvas.FrameDurationUs); };
        toEnd.Click    += (_, _) => { StopPlayback(); SetPlayhead(Project.DurationUs); };
        _btnPlay.Click += (_, _) => TogglePlay();

        _timecodeLabel.AutoSize = false;
        _timecodeLabel.Dock = DockStyle.Bottom;
        _timecodeLabel.Height = 26;
        _timecodeLabel.TextAlign = ContentAlignment.MiddleLeft;
        _timecodeLabel.ForeColor = UiTheme.Text;
        _timecodeLabel.Font = UiTheme.Mono(9.5f);
        _timecodeLabel.Margin = new Padding(14, 6, 0, 0);
        _timecodeLabel.Text = "00:00:00:00";

        flow.Controls.Add(toStart);
        flow.Controls.Add(back);
        flow.Controls.Add(_btnPlay);
        flow.Controls.Add(forward);
        flow.Controls.Add(toEnd);
        transport.Controls.Add(_timecodeLabel);
        transport.Controls.Add(flow);

        pane.Controls.Add(_monitor);
        pane.Controls.Add(transport);
        pane.Controls.Add(header);
        return pane;
    }

    private Control BuildInspectorPane()
    {
        var pane = new Panel { Dock = DockStyle.Fill, BackColor = UiTheme.Panel, Padding = new Padding(14, 12, 14, 12) };
        var inspectorScroll = new Panel { Dock = DockStyle.Fill, BackColor = UiTheme.Panel, AutoScroll = true };

        var header = new Panel
        {
            Dock = DockStyle.Top,
            Height = 62,
            BackColor = UiTheme.Panel,
        };
        var headerTitle = new Label
        {
            Text = "INSPECTOR",
            Dock = DockStyle.Top,
            Height = 30,
            ForeColor = UiTheme.Text,
            Font = UiTheme.Body(10.5f, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft,
        };
        var headerTabs = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            WrapContents = false,
            BackColor = UiTheme.Panel,
            Padding = new Padding(0, 2, 0, 0),
        };
        var clipTab = UiTheme.SmallButton("▣  Clip", "Jump to clip properties", 58);
        var trackTab = UiTheme.SmallButton("◈  Track", "Jump to track controls", 66);
        var projectTab = UiTheme.SmallButton("●  Project", "Jump to project details", 78);
        clipTab.Click += (_, _) => inspectorScroll.ScrollControlIntoView(_txtStart);
        trackTab.Click += (_, _) => inspectorScroll.ScrollControlIntoView(_chkMuted);
        projectTab.Click += (_, _) => inspectorScroll.ScrollControlIntoView(_projectInfo);
        headerTabs.Controls.Add(clipTab);
        headerTabs.Controls.Add(trackTab);
        headerTabs.Controls.Add(projectTab);
        header.Controls.Add(headerTabs);
        header.Controls.Add(headerTitle);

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
        _inspectorGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 112));
        _inspectorGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        _clipName.AutoSize = false;
        _clipName.Height = 28;
        _clipName.AutoEllipsis = true;
        _clipName.Width = 180;
        _clipName.ForeColor = UiTheme.Text;
        _clipName.Font = UiTheme.Body(11f, FontStyle.Bold);
        _clipName.Text = "no clip selected";

        _clipMeta.AutoSize = false;
        _clipMeta.Height = 58;
        _clipMeta.AutoEllipsis = true;
        _clipMeta.Width = 180;
        _clipMeta.ForeColor = UiTheme.TextDim;
        _clipMeta.Font = UiTheme.Mono(9f);
        _clipMeta.Text = "select a clip on the timeline";

        _projectInfo.AutoSize = false;
        _projectInfo.Height = 34;
        _projectInfo.Width = 180;
        _projectInfo.ForeColor = UiTheme.Text;
        _projectInfo.Font = UiTheme.Mono(9f);

        _historyInfo.AutoSize = false;
        _historyInfo.Height = 24;
        _historyInfo.Width = 180;
        _historyInfo.ForeColor = UiTheme.TextFaint;
        _historyInfo.Font = UiTheme.Mono(8.5f);

        foreach (var toggle in new[] { _chkMuted, _chkHidden })
        {
            toggle.Width = 220;
            toggle.Font = UiTheme.Body(9.5f);
            toggle.Margin = new Padding(0, 4, 0, 4);
        }

        var apply = _btnApply;
        apply.Dock = DockStyle.Top;
        apply.Height = 28;
        apply.Click += (_, _) => ApplyInspector();

        AddRow("PROJECT",    _projectInfo, heading: true);
        AddRow("History",    _historyInfo);
        AddRow("CLIP",       _clipName,    heading: true);
        AddRow(string.Empty, _clipMeta);
        AddRow("Start (s)",  _txtStart);
        AddRow("In (s)",     _txtIn);
        AddRow("Length (s)", _txtDuration);
        AddRow("Speed (x)",  _txtSpeed);
        AddRow("AUDIO",      null,         heading: true);
        AddRow("Volume",     BuildAudioSlider(_volumeSlider, _volumeValue));
        AddRow("Pan",        BuildAudioSlider(_panSlider, _panValue));
        AddRow("Fade in (s)", _txtFadeIn);
        AddRow("Fade out (s)", _txtFadeOut);
        AddRow("TRANSFORM",  null,         heading: true);
        AddRow("Zoom (%)",   _txtScale);
        AddRow("Opacity (%)", _txtOpacity);
        AddRow("Rotation (°)", _txtRotation);
        AddRow(string.Empty, apply);
        AddRow("TRACK",      null,         heading: true);
        AddRow(string.Empty, _chkMuted);
        AddRow(string.Empty, _chkHidden);

        var stack = new Panel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
        stack.Controls.Add(_inspectorGrid);

        inspectorScroll.Controls.Add(stack);
        pane.Controls.Add(inspectorScroll);
        pane.Controls.Add(header);
        return pane;
    }

    private static Control BuildAudioSlider(TrackBar slider, Label value)
    {
        slider.Dock = DockStyle.Fill;
        slider.Height = 30;
        slider.Margin = new Padding(0);
        value.AutoSize = false;
        value.Width = 48;
        value.Dock = DockStyle.Right;
        value.TextAlign = ContentAlignment.MiddleRight;
        value.ForeColor = UiTheme.TextDim;
        value.Font = UiTheme.Mono(8.5f);
        var host = new Panel { Height = 32, Width = 190, BackColor = UiTheme.Panel };
        host.Controls.Add(slider);
        host.Controls.Add(value);
        return host;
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
                ForeColor = UiTheme.Text,
                BackColor = UiTheme.Surface,
                Dock = DockStyle.Fill,
                Padding = new Padding(8, 3, 8, 3),
                Font = UiTheme.Body(9.5f, FontStyle.Bold),
                Margin = new Padding(0, row == 0 ? 0 : 10, 0, 5),
            };
            _inspectorGrid.Controls.Add(caption, 0, row);
            _inspectorGrid.SetColumnSpan(caption, 2);
            if (control is not null)
            {
                var detailRow = _inspectorGrid.RowCount++;
                _inspectorGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                control.Dock = DockStyle.Fill;
                control.Margin = new Padding(0, 2, 0, 3);
                _inspectorGrid.Controls.Add(control, 0, detailRow);
                _inspectorGrid.SetColumnSpan(control, 2);
            }

            return;
        }

        var text = new Label
        {
            Text = label,
            AutoSize = true,
            ForeColor = UiTheme.TextDim,
            Font = UiTheme.Body(9.5f),
            Margin = new Padding(0, 8, 10, 0),
        };

        if (string.IsNullOrEmpty(label) && control is not null)
        {
            text.Dispose();
            control.Dock = DockStyle.Top;
            control.Margin = new Padding(0, 5, 0, 5);
            _inspectorGrid.Controls.Add(control, 0, row);
            _inspectorGrid.SetColumnSpan(control, 2);
            return;
        }

        _inspectorGrid.Controls.Add(text, 0, row);
        if (control is not null)
        {
            control.Dock = DockStyle.Top;
            control.Margin = new Padding(0, 5, 0, 5);
            _inspectorGrid.Controls.Add(control, 1, row);
        }
    }

    private Control BuildTimelinePane()
    {
        var pane = new Panel { Dock = DockStyle.Fill, BackColor = UiTheme.Panel };

        var strip = new Panel { Dock = DockStyle.Top, Height = 32, BackColor = UiTheme.PanelSunken, Padding = new Padding(8, 4, 8, 2) };
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, BackColor = UiTheme.PanelSunken };

        var addTrack = UiTheme.SmallButton("+ Track", "Add another video layer", 0);
        addTrack.Click += (_, _) => AddVideoTrack();

        var fit = UiTheme.SmallButton("Fit", "Fit the sequence to the window (F)", 40);
        fit.Click += (_, _) => { _timeline.FitToView(); UpdateZoomLabel(); };

        var zoomOut = UiTheme.SmallButton("−", "Zoom out around the playhead (-)", 24);
        zoomOut.Click += (_, _) => { _timeline.ZoomBy(1 / 1.4, _playheadUs); UpdateZoomLabel(); };

        var zoomIn = UiTheme.SmallButton("+", "Zoom in around the playhead (+)", 24);
        zoomIn.Click += (_, _) => { _timeline.ZoomBy(1.4, _playheadUs); UpdateZoomLabel(); };

        var toPlayhead = UiTheme.SmallButton("Playhead", "Scroll the timeline to the playhead", 68);
        toPlayhead.Click += (_, _) => { _timeline.ScrollToPlayhead(); UpdateZoomLabel(); };

        var snap = new CheckBox
        {
            Text = "Snap",
            Checked = true,
            AutoSize = true,
            ForeColor = UiTheme.TextDim,
            Font = UiTheme.Body(8.5f),
            Margin = new Padding(8, 4, 8, 0),
        };
        snap.CheckedChanged += (_, _) => _timeline.SnapEnabled = snap.Checked;

        _zoomLabel.AutoSize = true;
        _zoomLabel.ForeColor = UiTheme.TextFaint;
        _zoomLabel.Font = UiTheme.Mono(7.5f);
        _zoomLabel.Margin = new Padding(4, 5, 0, 0);

        flow.Controls.Add(new Label { Text = "TIMELINE", AutoSize = true, ForeColor = UiTheme.TextHeading,
            Font = UiTheme.Body(8f, FontStyle.Bold), Margin = new Padding(2, 5, 16, 0) });
        flow.Controls.Add(addTrack);
        flow.Controls.Add(fit);
        flow.Controls.Add(zoomOut);
        flow.Controls.Add(zoomIn);
        flow.Controls.Add(toPlayhead);
        flow.Controls.Add(snap);
        flow.Controls.Add(_zoomLabel);
        strip.Controls.Add(flow);

        _timeline.Dock = DockStyle.Fill;
        _timelineVerticalScroll.Dock = DockStyle.Right;
        _timelineVerticalScroll.Width = LogicalToDeviceUnits(16);
        _timelineVerticalScroll.Minimum = 0;
        _timelineVerticalScroll.TabStop = false;
        _timelineScroll.Dock = DockStyle.Bottom;
        _timelineScroll.Minimum = 0;
        _timelineScroll.Maximum = ScrollSpan;
        _timelineScroll.LargeChange = ScrollSpan / 4;
        _timelineScroll.SmallChange = ScrollSpan / 40;
        _timelineScroll.TabStop = false;

        pane.Controls.Add(_timeline);
        pane.Controls.Add(_timelineVerticalScroll);
        pane.Controls.Add(_timelineScroll);
        pane.Controls.Add(strip);
        return pane;
    }

    /// <summary>Resolution of the timeline scrollbar: it works in fractions, not microseconds.</summary>
    private const int ScrollSpan = 1000;

    /// <summary>
    /// Translates the canvas view into scrollbar state. The canvas owns the scroll; the scrollbar is a
    /// display of it, so dragging and zooming cannot disagree about where the view is.
    /// </summary>
    private void SyncTimelineScroll()
    {
        if (_timelineScroll.IsDisposed || _syncingTimelineScroll)
        {
            return;
        }

        _syncingTimelineScroll = true;
        try
        {
            var large = Math.Max(1, (int)Math.Round(_timeline.ViewportFraction * ScrollSpan));
            _timelineScroll.LargeChange = large;
            _timelineScroll.SmallChange = Math.Max(1, large / 10);
            var reachable = Math.Max(0, _timelineScroll.Maximum - _timelineScroll.LargeChange + 1);
            _timelineScroll.Value = Math.Clamp((int)Math.Round(_timeline.ScrollFraction * reachable), 0, reachable);
            _timelineScroll.Enabled = _timeline.MaxScrollUs > 0;

            var verticalLarge = Math.Max(1, _timeline.Height);
            _timelineVerticalScroll.LargeChange = verticalLarge;
            _timelineVerticalScroll.SmallChange = Math.Max(1, LogicalToDeviceUnits(58));
            _timelineVerticalScroll.Maximum = Math.Max(verticalLarge, _timeline.ContentHeight);
            var verticalReachable = Math.Max(0, _timelineVerticalScroll.Maximum - verticalLarge + 1);
            _timelineVerticalScroll.Value = Math.Clamp(_timeline.VerticalScrollOffset, 0, verticalReachable);
            _timelineVerticalScroll.Enabled = _timeline.MaxVerticalScroll > 0;
        }
        finally
        {
            _syncingTimelineScroll = false;
        }

        UpdateZoomLabel();
    }

    private void ScrollBarScrolled()
    {
        if (_syncingTimelineScroll)
        {
            return;
        }

        var reachable = Math.Max(1, _timelineScroll.Maximum - _timelineScroll.LargeChange + 1);
        var fraction = Math.Clamp(_timelineScroll.Value / (double)reachable, 0, 1);
        _timeline.SetScroll((long)Math.Round(fraction * Math.Max(0, Project.DurationUs - _timeline.ViewportUs)));
    }

    private void VerticalScrollBarScrolled()
    {
        if (_syncingTimelineScroll)
        {
            return;
        }

        var reachable = Math.Max(0, _timelineVerticalScroll.Maximum - _timelineVerticalScroll.LargeChange + 1);
        _timeline.SetVerticalScroll(Math.Clamp(_timelineVerticalScroll.Value, 0, reachable));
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
        _timeline.ViewChanged += (_, _) =>
        {
            SyncTimelineScroll();
            // The status line describes the view, so a zoom or a scroll has to refresh it too.
            UpdateZoomLabel();
            UpdateViewDetail();
        };
        _timelineScroll.Scroll += (_, _) => ScrollBarScrolled();
        _timelineScroll.ValueChanged += (_, _) => ScrollBarScrolled();
        _timelineVerticalScroll.Scroll += (_, _) => VerticalScrollBarScrolled();
        _timelineVerticalScroll.ValueChanged += (_, _) => VerticalScrollBarScrolled();

        _media.DrawItem += MediaDrawItem;
        _media.SelectedIndexChanged += (_, _) => SelectAssetFromList();
        _media.DoubleClick += (_, _) => AddSelectedAssetToTimeline();
        _mediaThumbnailCache.ThumbnailReady += MediaThumbnailReady;

        _btnAddClip.Click += (_, _) => AddSelectedAssetToTimeline();
        _btnSplit.Click += (_, _) => SplitAtPlayhead();
        _btnDelete.Click += (_, _) => DeleteSelectedClip();
        _btnUndo.Click += (_, _) => UndoCommand();
        _btnRedo.Click += (_, _) => RedoCommand();
        _btnSave.Click += (_, _) => SaveProject(saveAs: false);
        _btnExport.Click += async (_, _) => await ExportWithDialog();
        _chkMuted.CheckedChanged += (_, _) => ApplyTrackFlags();
        _chkHidden.CheckedChanged += (_, _) => ApplyTrackFlags();
        foreach (var box in new[] { _txtSpeed, _txtScale, _txtOpacity, _txtRotation })
        {
            box.TextChanged += (_, _) => QueueTransformApply();
            box.KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Enter)
                {
                    _transformDebounce.Stop();
                    ApplyInspectorPropertiesFromInspector();
                    e.SuppressKeyPress = true;
                }
            };
        }
        _transformDebounce.Tick += (_, _) =>
        {
            _transformDebounce.Stop();
            ApplyInspectorPropertiesFromInspector();
        };
        foreach (var box in new[] { _txtFadeIn, _txtFadeOut })
        {
            box.TextChanged += (_, _) => QueueAudioApply();
            box.KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Enter)
                {
                    _audioDebounce.Stop();
                    ApplyAudioFromInspector();
                    e.SuppressKeyPress = true;
                }
            };
        }
        _volumeSlider.Scroll += (_, _) => QueueAudioApply();
        _panSlider.Scroll += (_, _) => QueueAudioApply();
        _audioDebounce.Tick += (_, _) =>
        {
            _audioDebounce.Stop();
            ApplyAudioFromInspector();
        };

        _clock.Tick += (_, _) => PlaybackTick();
        _autosaveClock.Tick += async (_, _) => await AutosaveAsync();
        _autosaveClock.Start();
        FormClosing += (_, _) => Shutdown();

        // While the view follows the sequence, a narrower window must re-fit instead of leaving the
        // end of the timeline off the right edge with no scrollbar to reach it.
        Resize += (_, _) =>
        {
            if (_timeline.AutoFit)
            {
                _timeline.FitToView();
            }

            SyncTimelineScroll();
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
            case Keys.Add:
            case Keys.Oemplus:
                _timeline.ZoomBy(1.4, _playheadUs);
                UpdateZoomLabel();
                return true;
            case Keys.Subtract:
            case Keys.OemMinus:
                _timeline.ZoomBy(1 / 1.4, _playheadUs);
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
        _audioDirty = true;
        _audioNote = string.Empty;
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
            Filter = "REA project (*.reaproj)|*.reaproj|Timeline project (*.reatl)|*.reatl|All files (*.*)|*.*",
        };

        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        var portable = Path.GetExtension(dialog.FileName).Equals(ProjectSerialization.Extension, StringComparison.OrdinalIgnoreCase)
            ? ProjectSerialization.Load(dialog.FileName) : null;
        var load = portable is null ? ProjectStore.Load(dialog.FileName) : null;
        var project = portable?.Project ?? load?.Project;
        if (project is null)
        {
            SetStatus("open failed: " + (portable?.Message ?? load?.Message ?? "unknown error"), StatusKind.Error);
            return;
        }

        StopPlayback();
        _session.Reset(project);
        _audioDirty = true;
        _audioNote = string.Empty;
        _projectPath = portable?.Path ?? load!.Path;
        _dirty = false;
        _playheadUs = 0;
        _timeline.PlayheadUs = 0;
        _timeline.SelectClip(null);
        _timeline.FitToView();
        if (portable?.Workspace is not null)
        {
            _timeline.RestoreView(portable.Workspace.PixelsPerSecond, portable.Workspace.ScrollUs);
            SetPlayhead(portable.Workspace.PlayheadUs);
        }
        RefreshMedia();
        RefreshInspector();
        RefreshHeader();
        UpdateTimecode();
        RequestFrame();

        var warnings = portable?.Warnings ?? load!.Warnings;
        var warningText = warnings.Count == 0 ? string.Empty : $" ({warnings.Count} warning(s): {warnings[0].Message})";
        SetStatus("opened " + Path.GetFileName(_projectPath) + warningText, warningText.Length == 0 ? StatusKind.Ok : StatusKind.Warn);
    }

    private void SaveProject(bool saveAs)
    {
        var path = _projectPath;
        if (saveAs || path is null)
        {
            using var dialog = new SaveFileDialog
            {
                Title = "Save the timeline project",
                Filter = "REA project (*.reaproj)|*.reaproj|Timeline project (*.reatl)|*.reatl",
                FileName = (Project.Name.Length == 0 ? "Untitled" : Project.Name) + ProjectSerialization.Extension,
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
            if (Path.GetExtension(path).Equals(ProjectSerialization.Extension, StringComparison.OrdinalIgnoreCase))
            {
                ProjectSerialization.Save(Project, CurrentWorkspaceState(), path);
            }
            else
            {
                ProjectStore.Save(Project, path);
            }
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

    private async void ImportMediaCommand()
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

        await ImportPathsAsync(dialog.FileNames);
    }

    /// <summary>Import through the engine's own asset rule, one history entry per file.</summary>
    private async Task ImportPathsAsync(IEnumerable<string> paths)
    {
        var imported = 0;
        var failures = new List<string>();

        foreach (var path in paths)
        {
            try
            {
                var info = await _mediaPipeline.ProbeAsync(path);
                if (info is null)
                {
                    throw new InvalidOperationException("ffprobe could not read the media file.");
                }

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
        SyncTimelineScroll();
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
        _poster.Image?.Dispose();
        _poster.Image = null;
        if (asset.Width <= 0 || asset.Height <= 0)
        {
            _poster.BackColor = UiTheme.Surface;
            _posterCaption.Text = $"AUDIO · {asset.AudioSampleRate:0} Hz · {asset.AudioChannels} ch";
            return;
        }

        _poster.BackColor = Color.Black;
        _posterCaption.Text = asset.FileName + " · loading preview…";
        var thumbWidth = Math.Max(120, _poster.Width);
        var sourceTime = Math.Min(asset.DurationUs / 10, Math.Max(0, asset.DurationUs - 1));
        var thumbnail = _mediaThumbnailCache.TryGet(asset, sourceTime, thumbWidth, Math.Max(48, _poster.Height - 16));
        if (thumbnail is not null)
        {
            _poster.Image = thumbnail;
            _posterCaption.Text = asset.FileName;
        }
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
        var selected = _timeline.SelectedClipIds.ToArray();
        var result = _session.Apply(selected.Length > 1 ? "Split selected clips" : "Split at playhead",
            project => TimelineEditor.SplitClipsAt(project, selected, _playheadUs));
        if (!result.Ok)
        {
            SetStatus("split refused: " + (result.Error?.Message ?? "no clip intersects the playhead"), StatusKind.Warn);
            return;
        }

        MarkDirty();
        _timeline.SelectClips(result.CreatedClipIds, result.CreatedClipId);
        _timeline.RefreshState();
        _timeline.FitIfFollowing();
        RefreshInspector();
        RefreshHeader();
        UpdateZoomLabel();
        UpdateTimecode();
        RequestFrame();
        SetStatus($"split {result.CreatedClipIds.Count} clip(s) at {TimelineMath.FormatTimecode(_playheadUs)}", StatusKind.Ok);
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

        var foundClip = Project.FindClip(clipId);
        var clip = foundClip?.Clip;
        if (clip is null || foundClip is null)
        {
            return;
        }

        var hasAudio = Project.FindAsset(clip.AssetId)?.HasAudio == true;
        var videoClip = foundClip.Value.Track.KindValue == TrackKind.Video;

        if (!TrySeconds(_txtIn, out var targetIn, out var error) ||
            !TrySeconds(_txtStart, out var targetStart, out error) ||
            !TrySeconds(_txtDuration, out var targetDuration, out error) ||
            !TrySpeed(out var speed, out error))
        {
            SetStatus("cannot apply: " + error, StatusKind.Error);
            return;
        }

        var scale = 1d;
        var opacity = 1d;
        var rotation = 0d;
        if (videoClip && !TryTransform(out scale, out opacity, out rotation, out error))
        {
            SetStatus("cannot apply: " + error, StatusKind.Error);
            return;
        }

        var volume = 1d;
        var pan = 0d;
        var fadeIn = 0L;
        var fadeOut = 0L;
        if (hasAudio && !TryAudioControls(out volume, out pan, out fadeIn, out fadeOut, out error))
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

        if (speed != clip.SpeedRatio && !ApplySpeed(clipId, speed, showStatus: false))
        {
            return;
        }

        if (hasAudio && !ApplyAudio(clipId, volume, pan, fadeIn, fadeOut, showStatus: false))
        {
            return;
        }

        if (videoClip)
        {
            ApplyTransform(clipId, scale, opacity, rotation, showStatus: false);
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

    private void QueueTransformApply()
    {
        if (_bindingInspector || SelectedClipId is null)
        {
            return;
        }

        _transformDebounce.Stop();
        _transformDebounce.Start();
    }

    private void QueueAudioApply()
    {
        if (_bindingInspector || SelectedClipId is null)
        {
            return;
        }

        _audioDebounce.Stop();
        _audioDebounce.Start();
    }

    private void ApplyInspectorPropertiesFromInspector()
    {
        if (_bindingInspector || SelectedClipId is not { } clipId)
        {
            return;
        }

        if (TrySpeed(out var speed, out _))
        {
            ApplySpeed(clipId, speed, showStatus: true);
        }

        var found = Project.FindClip(clipId);
        if (found?.Track.KindValue == TrackKind.Video && TryTransform(out var scale, out var opacity, out var rotation, out _))
        {
            ApplyTransform(clipId, scale, opacity, rotation, showStatus: true);
        }
    }

    private bool ApplySpeed(string clipId, double speed, bool showStatus)
    {
        var clip = Project.FindClip(clipId)?.Clip;
        if (clip is null || Math.Abs(clip.SpeedRatio - speed) < 1e-9)
        {
            return true;
        }

        var result = _session.Apply("Set clip speed", project => TimelineEditor.SetClipSpeed(project, clipId, speed));
        if (!result.Ok)
        {
            if (showStatus)
            {
                SetStatus("speed refused: " + (result.Error?.Message ?? "unknown"), StatusKind.Warn);
            }

            return false;
        }

        MarkDirty();
        _timeline.RefreshState();
        RefreshInspector();
        RefreshHeader();
        UpdateTimecode();
        RequestFrame();
        if (showStatus)
        {
            SetStatus("speed updated", StatusKind.Ok);
        }

        return true;
    }

    private void ApplyAudioFromInspector()
    {
        if (_bindingInspector || SelectedClipId is not { } clipId || !TryAudioControls(out var volume, out var pan, out var fadeIn, out var fadeOut, out _))
        {
            return;
        }

        ApplyAudio(clipId, volume, pan, fadeIn, fadeOut, showStatus: true);
    }

    private bool ApplyAudio(string clipId, double volume, double pan, long fadeIn, long fadeOut, bool showStatus)
    {
        var clip = Project.FindClip(clipId)?.Clip;
        if (clip is null || (Math.Abs(clip.Volume - volume) < 1e-9 && Math.Abs(clip.Pan - pan) < 1e-9
            && clip.FadeInDurationUs == fadeIn && clip.FadeOutDurationUs == fadeOut))
        {
            return true;
        }

        var result = _session.Apply("Set clip audio", project => TimelineEditor.SetClipAudio(project, clipId, volume, pan, fadeIn, fadeOut));
        if (!result.Ok)
        {
            if (showStatus)
            {
                SetStatus("audio change refused: " + (result.Error?.Message ?? "unknown"), StatusKind.Warn);
            }

            return false;
        }

        MarkDirty();
        _timeline.RefreshState();
        RefreshInspector();
        RequestFrame();
        if (showStatus)
        {
            SetStatus("audio controls updated", StatusKind.Ok);
        }

        return true;
    }

    private bool ApplyTransform(string clipId, double scale, double opacity, double rotation, bool showStatus)
    {
        var clip = Project.FindClip(clipId)?.Clip;
        if (clip is null || (Math.Abs(clip.Scale - scale) < 1e-9 && Math.Abs(clip.Opacity - opacity) < 1e-9
            && Math.Abs(clip.RotationDegrees - rotation) < 1e-9))
        {
            return true;
        }

        var result = _session.Apply("Set clip transform",
            project => TimelineEditor.SetClipTransform(project, clipId, scale, opacity, rotation));
        if (!result.Ok)
        {
            if (showStatus)
            {
                SetStatus("transform refused: " + (result.Error?.Message ?? "unknown"), StatusKind.Warn);
            }

            return false;
        }

        MarkDirty();
        _timeline.RefreshState();
        RefreshInspector();
        RequestFrame();
        if (showStatus)
        {
            SetStatus("transform updated", StatusKind.Ok);
        }

        return true;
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
        _playedFrames = 0;
        _playStartedMs = _playWatch.Elapsed.TotalMilliseconds;
        _playWatch.Restart();
        _clock.Start();
        _btnPlay.Text = "Pause";
        StartLivePreview();
        SetStatus("playing", StatusKind.Info);
        StartPreviewAudio();
    }

    /// <summary>
    /// Starts the playback decoder for the current playhead, at the size the monitor draws.
    ///
    /// Measuring the old path showed the cost was not compositing (7 ms) or scaling but starting and
    /// seeking an ffmpeg process per layer per frame (~93 ms of the 177 ms for one 1080p layer), so
    /// playback now runs the export's graph once and reads its frames in order. The still-frame
    /// compositor stays for scrubbing, where a 7 ms on-demand frame beats a graph that has to seek.
    /// </summary>
    private void StartLivePreview()
    {
        StopLivePreview();
        var (width, height) = _monitor.SuggestedFrameSize(Project.Canvas.Width, Project.Canvas.Height);
        _live = LivePreview.Start(Project, _playheadUs, width, height, out var error);
        _liveNote = _live is null ? "still-frame preview: " + error : string.Empty;
        if (_live is null && error.Length > 0)
        {
            SetStatus("playing without the live decoder: " + error, StatusKind.Warn);
        }
    }

    private void StopLivePreview()
    {
        _live?.Dispose();
        _live = null;
    }

    /// <summary>
    /// Gets the sequence's audio ready and starts it at the playhead. The mix is rendered once and
    /// reused until an edit invalidates it; while it is being prepared the picture plays on the
    /// stopwatch clock and switches to the audio clock the moment the device starts, anchored at the
    /// playhead so the switch cannot jump.
    /// </summary>
    private void StartPreviewAudio()
    {
        if (_audioPreparing)
        {
            return;
        }

        if (!_audioDirty && _audio.HasAudio)
        {
            BeginAudioPlayback(0);
            return;
        }

        if (!_audioDirty && !_audio.HasAudio)
        {
            SetStatus("playing (silent: this timeline has no audio)", StatusKind.Info);
            return;
        }

        _audioPreparing = true;
        var project = Project;
        var path = _audioPath;
        var token = _audioCts.Token;
        SetStatus("preparing preview audio\u2026", StatusKind.Info);

        Task.Run(() => SequenceAudio.Render(project, path, token), token).ContinueWith(task =>
        {
            var result = task.IsCompletedSuccessfully
                ? task.Result
                : new SequenceAudioResult { Success = false, Error = task.Exception?.GetBaseException().Message ?? "audio render failed" };

            OnUi(() =>
            {
                _audioPreparing = false;
                if (!result.Success)
                {
                    _audioReadyFailed(result.Error);
                    return;
                }

                _audioNote = string.Format(CultureInfo.InvariantCulture, "audio {0:0} ms", result.ElapsedMs);
                if (result.Silent)
                {
                    // The mix rendered as silence: keep it loaded so a later edit can reuse the file,
                    // but do not open the device for silence.
                    _audio.Load(new short[0], result.SampleRate, result.Channels);
                    _audioDirty = false;
                    SetStatus("playing (silent: every track is muted)", StatusKind.Info);
                    return;
                }

                try
                {
                    var (samples, rate, channels, _) = SequenceAudio.ReadSamples(result.Path);
                    _audio.Load(samples, rate, channels);
                    _audioDirty = false;
                }
                catch (Exception ex)
                {
                    _audioReadyFailed(ex.Message);
                    return;
                }

                BeginAudioPlayback(result.ElapsedMs);
            });
        }, TaskScheduler.Default);
    }

    private void _audioReadyFailed(string error)
    {
        _audioDirty = false;
        _audioNote = "no audio: " + error;
        SetStatus("playing without audio: " + error, StatusKind.Warn);
    }

    private void BeginAudioPlayback(double elapsedMs)
    {
        if (!_playing || _playheadUs >= Project.DurationUs)
        {
            return;
        }

        _audio.SeekUs(_playheadUs);
        if (!_audio.Play())
        {
            _audioNote = _audio.LastError.Length > 0 ? _audio.LastError : "the audio device is unavailable";
            SetStatus("playing without audio: " + _audioNote, StatusKind.Warn);
            return;
        }

        _lastAudioUs = _audio.PositionUs;
        _audioStallMs = 0;
        _audioLastProgressTicks = _playWatch.ElapsedTicks;
        _audioClock = true;
        SetStatus(elapsedMs > 0
            ? string.Format(CultureInfo.InvariantCulture, "playing (preview audio mixed in {0:0} ms)", elapsedMs)
            : "playing (preview audio)", StatusKind.Ok);
    }


    /// <summary>
    /// Optional per-tick trace of the playback clock, written to the file named by REA_AUDIO_TRACE.
    /// A transport that jumps needs the numbers behind it (device position, anchor, what the picture
    /// followed), and the status bar only holds the last one.
    /// </summary>
    private System.IO.StreamWriter? _clockTrace;

    private void TraceClock(long target, string source)
    {
        if (_clockTrace is null)
        {
            var path = Environment.GetEnvironmentVariable("REA_AUDIO_TRACE");
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            try
            {
                _clockTrace = new System.IO.StreamWriter(path, append: false) { AutoFlush = true };
                _clockTrace.WriteLine("watch_ms,origin_us,target_us,device_position_us,anchor_frames,published,queued,playing,source");
            }
            catch (Exception ex)
            {
                _audioNote = "clock trace unavailable: " + ex.Message;
                return;
            }
        }

        _clockTrace.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0},{1},{2},{3},{4},{5},{6},{7},{8}",
            _playWatch.ElapsedMilliseconds, _playOriginUs, target, _audio.PositionUs, _audio.AnchorFrames,
            _audio.PublishedDeviceFrames, _audio.QueuedBuffers, _audio.IsPlaying, source));
    }

    private void PlaybackTick()
    {
        // While the device is playing, the sample it has finished is the clock: the picture follows the
        // sound instead of both following a wall clock that does not know about a stalled decode.
        long target;
        if (_audioClock && _audio.IsPlaying && _audio.HasAudio)
        {
            var deviceUs = _audio.PositionUs;
            if (deviceUs > _lastAudioUs)
            {
                _lastAudioUs = deviceUs;
                _audioStallMs = 0;
                _audioLastProgressTicks = _playWatch.ElapsedTicks;
                target = Math.Max(_playheadUs, deviceUs);
            }
            else
            {
                // A device that accepted the samples and then stopped consuming them - a virtual output
                // with nothing behind it does exactly this - leaves PositionUs standing still. Following
                // it froze the playhead, and with it the picture, while the status still said 'playing'.
                // After a short grace period the timeline clock takes over and the note says why.
                _audioStallMs = (int)Math.Min(int.MaxValue,
                    (_playWatch.ElapsedTicks - _audioLastProgressTicks) * 1000L / Stopwatch.Frequency);
                if (_audioStallMs < AudioStallGraceMs)
                {
                    target = Math.Max(_playheadUs, deviceUs);
                }
                else
                {
                    _audioClock = false;
                    var detail = string.Format(CultureInfo.InvariantCulture,
                        "queued {0} buffer(s), device at {1:0.000} s{2}",
                        _audio.QueuedBuffers, _audio.DevicePositionUs / 1_000_000.0,
                        _audio.LastError.Length > 0 ? ", last error: " + _audio.LastError : string.Empty);
                    _audioNote = _audio.LastError.Length > 0
                        ? "preview audio stopped: " + _audio.LastError
                        : "the audio device is not advancing (" + detail + "); the preview is on the timeline clock";
                    SetStatus("playing without audio: " + _audioNote, StatusKind.Warn);
                    target = _playheadUs;
                    _playOriginUs = _playheadUs;
                    _playWatch.Restart();
                }
            }
        }
        else
        {
            if (_audioClock)
            {
                // Audio ran out (or stopped): hand the clock back to the stopwatch without a jump.
                _audioClock = false;
                if (_audio.LastError.Length > 0)
                {
                    _audioNote = "preview audio stopped: " + _audio.LastError;
                }

                _playOriginUs = _playheadUs;
                _playWatch.Restart();
            }

            // Stopwatch ticks retain sub-millisecond precision even when WinForms ticks arrive late.
            // The origin is reset on every seek and audio handoff, so delayed UI ticks never accumulate.
            target = _playOriginUs + (long)((Int128)_playWatch.ElapsedTicks * 1_000_000 / Stopwatch.Frequency);
        }

        TraceClock(target, _audioClock ? "audio" : "watch");


        if (target >= Project.DurationUs)
        {
            SetPlayhead(Project.DurationUs);
            StopPlayback();
            return;
        }

        var frame = SequenceEvaluator.FrameIndexAt(target, Project.Canvas);
        var frameUs = SequenceEvaluator.FrameStartUs(frame, Project.Canvas);
        // FrameStartUs truncates fractional microseconds. Move to the first representable instant
        // inside that frame so the playhead and transport resolve to the same frame index.
        if (SequenceEvaluator.FrameIndexAt(frameUs, Project.Canvas) < frame)
        {
            frameUs++;
        }
        if (frameUs != _playheadUs)
        {
            _playheadUs = frameUs;
            _syncingPlayhead = true;
            _timeline.PlayheadUs = frameUs;
            _syncingPlayhead = false;
            // Repaint and scroll only when a new frame is due; timer ticks between frames do no UI work.
            _timeline.EnsurePlayheadVisible();
            UpdateTimecode();
        }

        // The live graph hands over the newest frame that is not ahead of the clock, and the timer is
        // the only thing asking for one. When it is unavailable the still-frame compositor keeps the
        // old behaviour, including its ~80 ms throttle: a decode request per tick with nothing pacing
        // the decoder would queue work faster than it completes.
        if (_live is not null)
        {
            var clockStart = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_live.TryTakeFrame(frameUs, out var picture))
            {
                LastFrameMs = (System.Diagnostics.Stopwatch.GetTimestamp() - clockStart) * 1000.0
                    / System.Diagnostics.Stopwatch.Frequency;
                _monitor.SetFrame(picture);
                _playedFrames++;
                // Keep the monitor annotation stable while playing. The transport timecode below the
                // monitor is the authoritative frame-accurate clock; drawing a millisecond clock over
                // every preview frame made the playback time appear to flicker.
                _monitor.Overlay = _preview.Describe(Project, frameUs);
            }
            else if (_live.Ended)
            {
                // The run reached the end of the sequence: stop where the timeline ends.
                SetPlayhead(Project.DurationUs);
                StopPlayback();
                return;
            }
        }
        else if (_playWatch.ElapsedMilliseconds - _lastFrameMs >= 80)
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
        var shownSeconds = _playWatch.Elapsed.TotalSeconds;
        _playWatch.Stop();
        _audioClock = false;
        _audio.Pause();
        _btnPlay.Text = "Play";

        // The live counters are read before the decoder is stopped, so the report describes the run
        // that just happened rather than a disposed object.
        var dropped = _live?.FramesDropped ?? 0;
        var starved = _live?.Underruns ?? 0;
        var decoderError = _live?.Error;
        StopLivePreview();

        // Playback rate is reported rather than assumed: the honest figure is the number of frames the
        // monitor actually displayed per second of timeline.
        var summary = shownSeconds > 0.2
            ? string.Format(CultureInfo.InvariantCulture,
                "paused at {0}  |  {1} frames in {2:0.0} s ({3:0.0} fps)  |  {4} dropped, {5} starved  |  frame {6:0.#} ms",
                TimelineMath.FormatTimecode(_playheadUs), _playedFrames, shownSeconds,
                _playedFrames / shownSeconds, dropped, starved, LastFrameMs)
            : "paused at " + TimelineMath.FormatTimecode(_playheadUs);
        var notes = new[] { _audioNote, _liveNote, decoderError is { Length: > 0 } ? "decoder: " + decoderError : string.Empty }
            .Where(n => n.Length > 0);
        var joined = string.Join("  |  ", notes);
        SetStatus(summary + (joined.Length > 0 ? "  |  " + joined : string.Empty), StatusKind.Info);
    }

    /// <summary>How long the picture follows a device that is not advancing before the timeline clock takes over.</summary>
    private const int AudioStallGraceMs = 250;

    /// <summary>Device position seen on the previous tick, and how long it has stood still.</summary>
    private long _lastAudioUs;
    private int _audioStallMs;
    private long _audioLastProgressTicks;

    private void SetPlayhead(long us)
    {
        _playheadUs = Math.Clamp(us, 0, Math.Max(0, Project.DurationUs));
        _syncingPlayhead = true;
        _timeline.PlayheadUs = _playheadUs;
        _syncingPlayhead = false;

        // A seek moves the sound with the picture. While playing this re-anchors the device and
        // restarts the decoder at the new position - a playback run is sequential, so jumping inside
        // one would mean decoding everything it skipped; while paused it only moves the next start.
        if (_playing)
        {
            _audio.SeekUs(_playheadUs);
            _playOriginUs = _playheadUs;
            _playWatch.Restart();
            // Running off the end lands the playhead on the sequence duration, which is the start of a
            // frame that does not exist: asking the graph to decode from there only produced a 'frame N
            // is outside the sequence' note in the status bar at the end of every playback run.
            if (_playheadUs < Project.DurationUs)
            {
                StartLivePreview();
            }
        }
        else if (_audio.HasAudio)
        {
            _audio.SeekUs(_playheadUs);
        }

        UpdateTimecode();
        RequestFrame();
    }

    /// <summary>
    /// The instant the monitor should show. The playhead may sit exactly on the sequence duration (the
    /// transport is allowed to reach the end), and that instant belongs to no frame; the picture there is
    /// the last frame, which is what one microsecond earlier resolves to.
    /// </summary>
    private long MonitorAtUs()
    {
        var duration = Project.DurationUs;
        return duration > 0 && _playheadUs >= duration ? duration - 1 : _playheadUs;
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
        var at = MonitorAtUs();
        var overlay = _preview.Describe(project, at);
        var (frameWidth, frameHeight) = _monitor.SuggestedFrameSize(project.Canvas.Width, project.Canvas.Height);
        var clock = System.Diagnostics.Stopwatch.StartNew();

        Task.Run(() =>
        {
            // A decoder failure must not kill the continuation: without this the frame task faulted
            // and the monitor silently kept showing the previous state (or its placeholder) forever.
            try
            {
                return _preview.FrameAt(project, at, frameWidth, frameHeight);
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
                LastFrameMs = clock.Elapsed.TotalMilliseconds;
                if (generation == _renderGeneration)
                {
                    _monitor.SetFrame(frame);
                    if (_playing)
                    {
                        _playedFrames++;
                    }
                }
                else
                {
                    SafeDispose(frame);
                }

                var error = RenderError;
                RenderError = null;
                _monitor.Overlay = error is null
                    ? overlay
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

        var total = PreviewMonitor.Timecode(Project.DurationUs, Project.Canvas);
        var now = PreviewMonitor.Timecode(_playheadUs, Project.Canvas);
        var timecode = now + " / " + total;
        if (!string.Equals(_lastTimecodeText, timecode, StringComparison.Ordinal))
        {
            _lastTimecodeText = timecode;
            _timecodeLabel.Text = timecode;
        }
        UpdateViewDetail();
    }

    /// <summary>
    /// The status line's zoom, view range and frame time.
    ///
    /// This used to be written only from <see cref="UpdateTimecode"/>, which runs when the playhead
    /// moves, so zooming or scrolling left the status bar reporting the zoom and the view it had
    /// before the gesture — the pane said 203 px/s while the status bar still said 104, and the view
    /// range never changed at all. It is cheap string formatting with no repaint of the monitor, so
    /// the view-changed handler can call it on every scroll.
    /// </summary>
    private void UpdateViewDetail()
    {
        var detail = string.Format(CultureInfo.InvariantCulture,
            "zoom {0:0} px/s   |   {1} clip(s)   |   {2:0.000} s   |   {3}   |   view {4:0.00}-{5:0.00} s   |   frame {6:0} ms",
            _timeline.PixelsPerSecond, Project.AllClips.Count(), TimelineMath.ToSeconds(Project.DurationUs),
            TimelineMath.FormatTimecode(_playheadUs),
            _timeline.ScrollUs / 1_000_000.0, (_timeline.ScrollUs + _timeline.ViewportUs) / 1_000_000.0,
            LastFrameMs);
        if (string.Equals(_lastViewDetail, detail, StringComparison.Ordinal))
        {
            return;
        }

        _lastViewDetail = detail;
        _status.Detail = detail;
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

    private bool TryTransform(out double scale, out double opacity, out double rotation, out string error)
    {
        scale = 1;
        opacity = 1;
        rotation = 0;
        error = string.Empty;

        if (!double.TryParse(_txtScale.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var scalePercent)
            || scalePercent < 10 || scalePercent > 400)
        {
            error = "zoom must be between 10 and 400 percent";
            return false;
        }

        if (!double.TryParse(_txtOpacity.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var opacityPercent)
            || opacityPercent < 0 || opacityPercent > 100)
        {
            error = "opacity must be between 0 and 100 percent";
            return false;
        }

        if (!double.TryParse(_txtRotation.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out rotation)
            || rotation < -180 || rotation > 180)
        {
            error = "rotation must be between -180 and 180 degrees";
            return false;
        }

        scale = scalePercent / 100.0;
        opacity = opacityPercent / 100.0;
        return true;
    }

    private bool TrySpeed(out double speed, out string error)
    {
        speed = 1;
        error = string.Empty;
        if (!double.TryParse(_txtSpeed.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out speed)
            || !double.IsFinite(speed) || speed < TimelineMath.MinSpeedRatio || speed > TimelineMath.MaxSpeedRatio)
        {
            error = $"speed must be between {TimelineMath.MinSpeedRatio:0.##}x and {TimelineMath.MaxSpeedRatio:0.##}x";
            return false;
        }

        return true;
    }

    private bool TryAudioControls(out double volume, out double pan, out long fadeInUs, out long fadeOutUs, out string error)
    {
        volume = _volumeSlider.Value / 100.0;
        pan = _panSlider.Value / 100.0;
        fadeInUs = 0;
        fadeOutUs = 0;
        error = string.Empty;
        if (!TrySeconds(_txtFadeIn, out fadeInUs, out error) || !TrySeconds(_txtFadeOut, out fadeOutUs, out error))
        {
            return false;
        }

        return true;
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
        _btnApply.Enabled = !_busy && SelectedClipId is not null;
        _btnExport.Enabled = !_busy && Project.DurationUs > 0;
        _btnSave.Enabled = !_busy;
        _btnAddClip.Enabled = !_busy && _media.SelectedItem is MediaAsset;
        SyncTimelineScroll();
    }

    private void RefreshMedia()
    {
        var previous = _selectedAssetId;
        _media.BeginUpdate();
        _media.Items.Clear();
        foreach (var asset in Project.Assets.Where(asset => _mediaFilter switch
        {
            MediaFilter.Video => asset.Width > 0 && asset.Height > 0,
            MediaFilter.Audio => asset.Width <= 0 || asset.Height <= 0,
            _ => true,
        }))
        {
            _media.Items.Add(asset);
        }

        _media.EndUpdate();
        _mediaEmptyState.Visible = _media.Items.Count == 0;
        _mediaEmptyState.BringToFront();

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

    private void SetMediaFilter(MediaFilter filter)
    {
        _mediaFilter = filter;
        if (_mediaAllFilter is not null) _mediaAllFilter.BackColor = filter == MediaFilter.All ? UiTheme.AccentDim : UiTheme.PanelRaised;
        if (_mediaVideoFilter is not null) _mediaVideoFilter.BackColor = filter == MediaFilter.Video ? UiTheme.AccentDim : UiTheme.PanelRaised;
        if (_mediaAudioFilter is not null) _mediaAudioFilter.BackColor = filter == MediaFilter.Audio ? UiTheme.AccentDim : UiTheme.PanelRaised;
        RefreshMedia();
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

        var audioOnly = asset.Width <= 0 || asset.Height <= 0;
        var badge = audioOnly ? "A" : "V";
        var badgeColor = audioOnly ? UiTheme.ClipAudioTop : UiTheme.Accent;
        using (var badgePath = UiTheme.RoundedRect(new Rectangle(e.Bounds.X + 8, e.Bounds.Y + 13, 22, 16), 3f))
        using (var badgeFill = new SolidBrush(Color.FromArgb(52, badgeColor.R, badgeColor.G, badgeColor.B)))
        using (var badgeText = new SolidBrush(badgeColor))
        using (var badgeFont = UiTheme.Body(7f, FontStyle.Bold))
        {
            e.Graphics.FillPath(badgeFill, badgePath);
            TextRenderer.DrawText(e.Graphics, badge, badgeFont,
                new Rectangle(e.Bounds.X + 8, e.Bounds.Y + 13, 22, 16), badgeText.Color,
                TextFormatFlags.NoPadding | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        using (var nameFont = UiTheme.Body(8.5f, FontStyle.Bold))
        using (var nameBrush = new SolidBrush(UiTheme.Text))
        {
            TextRenderer.DrawText(e.Graphics, asset.FileName, nameFont,
                new Rectangle(e.Bounds.X + 38, e.Bounds.Y + 7, e.Bounds.Width - 44, 18), nameBrush.Color,
                TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        using var metaFont = UiTheme.Mono(7.5f);
        using var metaBrush = new SolidBrush(UiTheme.TextFaint);
        var meta = audioOnly
            ? string.Format(CultureInfo.InvariantCulture, "{0}  ·  {1} Hz  ·  {2} ch",
                TimelineMath.FormatTimecode(asset.DurationUs), asset.AudioSampleRate, asset.AudioChannels)
            : string.Format(CultureInfo.InvariantCulture, "{0}  ·  {1}x{2}  ·  {3} fps",
                TimelineMath.FormatTimecode(asset.DurationUs), asset.Width, asset.Height,
                asset.Fps.ToString("0.##", CultureInfo.InvariantCulture));
        if (available is MediaAvailability.Missing or MediaAvailability.Changed)
        {
            meta += "  ·  " + available.ToString().ToUpperInvariant();
        }
        TextRenderer.DrawText(e.Graphics, meta, metaFont,
            new Rectangle(e.Bounds.X + 38, e.Bounds.Y + 25, e.Bounds.Width - 44, 16), metaBrush.Color,
            TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
    }

    private void MediaThumbnailReady()
    {
        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }

        try
        {
            BeginInvoke((MethodInvoker)(() =>
            {
                _media.Invalidate();
                if (_media.SelectedItem is MediaAsset)
                {
                    SelectAssetFromList();
                }
            }));
        }
        catch (InvalidOperationException)
        {
            // The form can close between the handle check and BeginInvoke.
        }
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
                _txtSpeed.Text = "-";
                _txtFadeIn.Text = "-";
                _txtFadeOut.Text = "-";
                _txtScale.Text = "-";
                _txtOpacity.Text = "-";
                _txtRotation.Text = "-";
                _txtStart.Enabled = false;
                _txtIn.Enabled = false;
                _txtDuration.Enabled = false;
                _txtSpeed.Enabled = false;
                _txtFadeIn.Enabled = false;
                _txtFadeOut.Enabled = false;
                _volumeSlider.Enabled = false;
                _panSlider.Enabled = false;
                _volumeValue.Text = "–";
                _panValue.Text = "–";
                _txtScale.Enabled = false;
                _txtOpacity.Enabled = false;
                _txtRotation.Enabled = false;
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
            var mediaDetail = asset is null
                ? "media missing"
                : asset.Width > 0
                    ? $"{asset.Width}x{asset.Height}  ·  {asset.Fps:0.##} fps"
                    : $"audio  ·  {asset.AudioSampleRate} Hz  ·  {asset.AudioChannels} ch";
            _clipMeta.Text = $"{track.Name}  ·  {asset?.FileName ?? "missing media"}\n" +
                             $"in {TimelineMath.FormatTimecode(clip.SourceInUs)}  ·  end {TimelineMath.FormatTimecode(clip.TimelineEndUs)}\n" +
                             mediaDetail;

            _txtStart.Enabled = true;
            _txtIn.Enabled = true;
            _txtDuration.Enabled = true;
            _txtSpeed.Enabled = true;
            _txtStart.Text = Seconds(clip.TimelineStartUs);
            _txtIn.Text = Seconds(clip.SourceInUs);
            _txtDuration.Text = Seconds(clip.SourceDurationUs);
            _txtSpeed.Text = clip.SpeedRatio.ToString("0.##", CultureInfo.InvariantCulture);
            var hasAudio = asset?.HasAudio == true;
            _txtFadeIn.Enabled = hasAudio;
            _txtFadeOut.Enabled = hasAudio;
            _volumeSlider.Enabled = hasAudio;
            _panSlider.Enabled = hasAudio;
            _volumeSlider.Value = Math.Clamp((int)Math.Round(clip.Volume * 100), _volumeSlider.Minimum, _volumeSlider.Maximum);
            _panSlider.Value = Math.Clamp((int)Math.Round(clip.Pan * 100), _panSlider.Minimum, _panSlider.Maximum);
            _volumeValue.Text = $"{clip.Volume:0.##}x";
            _panValue.Text = clip.Pan == 0 ? "Center" : clip.Pan < 0 ? $"{Math.Abs(clip.Pan):0.##} L" : $"{clip.Pan:0.##} R";
            _txtFadeIn.Text = Seconds(clip.FadeInDurationUs);
            _txtFadeOut.Text = Seconds(clip.FadeOutDurationUs);
            var videoClip = track.KindValue == TrackKind.Video;
            _txtScale.Enabled = videoClip;
            _txtOpacity.Enabled = videoClip;
            _txtRotation.Enabled = videoClip;
            _txtScale.Text = (clip.Scale * 100).ToString("0.##", CultureInfo.InvariantCulture);
            _txtOpacity.Text = (clip.Opacity * 100).ToString("0.##", CultureInfo.InvariantCulture);
            _txtRotation.Text = clip.RotationDegrees.ToString("0.##", CultureInfo.InvariantCulture);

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

        var probe = HardwareProbe.Probe();
        using var settings = new ExportOptionsDialog(probe);
        if (settings.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        var options = settings.Options;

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

        await ExportTo(dialog.FileName, options);
    }

    private async Task ExportTo(string outputPath, ExportOptions options)
    {
        StopPlayback();
        SetBusy(true);
        var cts = new CancellationTokenSource();
        _exportCts = cts;
        using var progress = new ExportProgressDialog();
        progress.CancelRequested += cts.Cancel;
        progress.Show(this);

        var logDirectory = Path.Combine(AppContext.BaseDirectory, "logs");
        Directory.CreateDirectory(logDirectory);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var logPath = Path.Combine(logDirectory, "workspace-export-" + stamp + ".log");
        var lines = new List<string>();
        var linesGate = new object();

        var exporter = new ExportEngine();
        exporter.ProgressChanged += fraction =>
        {
            var percent = (int)Math.Round(Math.Clamp(fraction, 0, 1) * 100);
            OnUi(() =>
            {
                SetStatus($"exporting {percent}%…", StatusKind.Info);
                progress.Report(fraction, $"Exporting {percent}%…");
            });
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
            result = await exporter.ExportAsync(project, outputPath, options, logPath, cts.Token);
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
            progress.Complete("Export complete.");
        }
        else
        {
            SetStatus("export failed: " + result.Error, StatusKind.Error);
            progress.Complete(result.Error == "cancelled" ? "Export cancelled." : "Export failed.");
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
        // Every edit path can change the mix (a moved clip, a mute, a deleted clip), so the rendered
        // preview audio is rebuilt before the next play rather than played stale.
        _audioDirty = true;

        // A playback run is a graph built from the timeline as it was when playback started, so an
        // edit during playback would otherwise keep showing the old cut until the run ended. Restarting
        // at the playhead keeps the picture on the timeline being edited.
        if (_playing && _live is not null)
        {
            StartLivePreview();
        }

        RefreshHeader();
    }

    private WorkspaceState CurrentWorkspaceState() => new()
    {
        PlayheadUs = _playheadUs,
        PixelsPerSecond = _timeline.PixelsPerSecond,
        ScrollUs = _timeline.ScrollUs,
    };

    private async Task AutosaveAsync()
    {
        if (!_dirty || _busy || IsDisposed)
        {
            return;
        }

        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "REA Video Trim", "recovery");
        var path = Path.Combine(directory, Project.Id + ".reaproj");
        var project = Project;
        var state = CurrentWorkspaceState();
        try
        {
            await Task.Run(() => ProjectSerialization.Save(project, state, path));
            SetStatus("autosaved recovery snapshot", StatusKind.Info);
        }
        catch (Exception ex)
        {
            SetStatus("autosave failed: " + ex.Message, StatusKind.Warn);
        }
    }

    /// <summary>
    /// Looks for the newest recovery snapshot on startup without changing the current project. A user
    /// can deliberately open the snapshot from the normal File/Open workflow after seeing the warning;
    /// automatic replacement would be surprising when the app is launched with an explicit project.
    /// </summary>
    private void CheckForRecoverySnapshot()
    {
        try
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "REA Video Trim", "recovery");
            if (!Directory.Exists(directory)) return;

            var newest = Directory.EnumerateFiles(directory, "*" + ProjectSerialization.Extension)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (newest is null) return;

            var recovery = ProjectSerialization.Load(newest);
            if (!recovery.Ok || recovery.Project is null) return;
            if (_projectPath is not null && recovery.Project.ModifiedUtcUs <= Project.ModifiedUtcUs) return;

            SetStatus("Recovery snapshot detected: " + Path.GetFileName(newest) + ". Open it from File > Open if needed.", StatusKind.Warn);
        }
        catch (IOException)
        {
            // A locked or deleted recovery file must not block startup.
        }
        catch (UnauthorizedAccessException)
        {
            // The recovery directory is optional and can be unavailable under a restricted profile.
        }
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
        _autosaveClock.Stop();
        _transformDebounce.Stop();
        _audioDebounce.Stop();
        _exportCts?.Cancel();
        _audioCts.Cancel();
        _audio.Dispose();
        try
        {
            if (File.Exists(_audioPath))
            {
                File.Delete(_audioPath);
            }
        }
        catch
        {
            // A leftover temp file is harmless and is overwritten next time.
        }

        // The decoder process outlives the window otherwise: a killed application would leave ffmpeg
        // holding the clip open.
        StopLivePreview();
        _preview.Dispose();
        _poster.Image?.Dispose();
        _mediaThumbnailCache.ThumbnailReady -= MediaThumbnailReady;
        _mediaThumbnailCache.Dispose();
        _mediaPipeline.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            StopLivePreview();
            _clock.Dispose();
            _autosaveClock.Dispose();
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
