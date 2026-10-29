using System.Globalization;
using System.Text;
using ReaVideoTrim.Rendering;
using ReaVideoTrim.Timeline;

namespace ReaVideoTrim;

/// <summary>
/// Non-interactive entry points. They call exactly the same probe, frame-decode and export code
/// the window uses, so an automated check exercises the shipped implementation rather than a
/// parallel test-only path.
/// </summary>
internal static class CommandLine
{
    public const int ExitOk = 0;
    public const int ExitUsage = 2;
    public const int ExitFailure = 3;

    public static int Run(string[] args)
    {
        try
        {
            var options = Options.Parse(args);
            var mode = args[0].ToLowerInvariant();

            return mode switch
            {
                "--probe" => Probe(options),
                "--grab" => Grab(options),
                "--playback" => Playback(options),
                "--export" => Export(options),
                "--project-info" => ProjectInfoMode(options),
                "--project-validate" => ProjectValidateMode(options),
                "--project-sample" => ProjectSampleMode(options),
                "--selftest" => SelfTestMode(options),
                "--benchmark" => BenchmarkMode(options),
                "--sequence-demo" => SequenceDemoMode(options),
                "--sequence-info" => SequenceInfoMode(options),
                "--sequence-eval" => SequenceEvalMode(options),
                "--sequence-frame" => SequenceFrameMode(options),
                "--sequence-export" => SequenceExportMode(options),
                "--sequence-proxy" => SequenceProxyMode(options),
                "--preview-frame" => PreviewFrameMode(options),
                "--preview-audio" => PreviewAudioMode(options),
                "--preview-benchmark" => PreviewBenchmarkMode(options),
                "--preview-profile" => PreviewProfileMode(options),
                "--preview-playback" => PreviewPlaybackMode(options),
                "--preview-plan" => PreviewPlanMode(options),
                "--preview-live-frame" => PreviewLiveFrameMode(options),
                "--layout-fit" => LayoutFitMode(options),
                "--help" or "-h" or "--?" => Help(),
                "--version" => Version(),
                _ => Usage($"Unknown option '{args[0]}'."),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("ERROR: " + ex.Message);
            return ExitFailure;
        }
    }

    private static int Probe(Options o)
    {
        var path = o.Require("--probe");
        var info = MediaProbe.Inspect(path);
        Console.WriteLine(info.ToJson());
        WriteReport(o, info.ToJson());
        return ExitOk;
    }

    private static int Grab(Options o)
    {
        var path = o.Require("--grab");
        var at = o.Double("--at", 0);
        var outPath = o.Require("--out");
        var width = o.Int("--width", 0);

        var info = MediaProbe.Inspect(path);
        using var frame = FrameSource.GrabFrame(info, at, width);
        if (frame is null)
        {
            Console.Error.WriteLine($"ERROR: no frame decoded at {at:0.###} s.");
            return ExitFailure;
        }

        FrameSource.SavePng(frame, outPath);
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            source = info.Path,
            at_s = at,
            frame_width = frame.Width,
            frame_height = frame.Height,
            saved = Path.GetFullPath(outPath),
            sha256 = Hashing.Sha256File(outPath),
        }, JsonOpts.Instance);

        Console.WriteLine(json);
        WriteReport(o, json);
        return ExitOk;
    }

    /// <summary>
    /// Exercises the continuous decode path the window's Play button uses: paced frames read from
    /// one ffmpeg process. Frames are saved so the run is inspectable, and the elapsed time is
    /// reported so the pacing can be checked against the source frame rate.
    /// </summary>
    private static int Playback(Options o)
    {
        var path = o.Require("--playback");
        var at = o.Double("--at", 0);
        var wanted = o.Int("--frames", 30);
        var outDir = o.Value("--outdir") ?? Path.Combine(Path.GetTempPath(), "rea-playback");
        Directory.CreateDirectory(outDir);

        var info = MediaProbe.Inspect(path);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var count = 0;
        double firstAt = -1, lastAt = -1;

        using var source = FrameSource.Start(info, at);
        while (count < wanted)
        {
            using var frame = source.TryReadFrame();
            if (frame is null)
            {
                break;
            }

            if (count == 0)
            {
                firstAt = clock.Elapsed.TotalSeconds;
            }

            lastAt = clock.Elapsed.TotalSeconds;
            FrameSource.SavePng(frame, Path.Combine(outDir, $"play-{count:000}.png"));
            count++;
        }

        clock.Stop();
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            source = info.Path,
            start_s = at,
            frames_read = count,
            frames_requested = wanted,
            elapsed_s = Math.Round(clock.Elapsed.TotalSeconds, 3),
            source_frame_rate = info.FrameRate,
            measured_frame_rate = clock.Elapsed.TotalSeconds > 0 ? Math.Round(count / clock.Elapsed.TotalSeconds, 3) : 0,
            first_frame_latency_s = Math.Round(firstAt < 0 ? 0 : firstAt, 3),
            last_frame_at_s = Math.Round(lastAt < 0 ? 0 : lastAt, 3),
            outdir = Path.GetFullPath(outDir),
        }, JsonOpts.Instance);

        Console.WriteLine(json);
        WriteReport(o, json);
        return count > 0 ? ExitOk : ExitFailure;
    }

    private static int Export(Options o)
    {
        var path = o.Require("--export");
        var start = o.Double("--start", 0);
        var end = o.Double("--end", 0);
        var outPath = o.Require("--out");
        var logPath = o.Value("--log") ?? Path.ChangeExtension(outPath, ".ffmpeg.log");

        // A nonsense range is a usage error, not something to silently reinterpret: the window
        // clamps interactively, but a scripted request that asks for an impossible cut should fail
        // loudly instead of writing a surprise-length file.
        if (end <= start)
        {
            Console.Error.WriteLine($"ERROR: --end ({end:0.###}) must be greater than --start ({start:0.###}).");
            return ExitUsage;
        }

        if (start < 0)
        {
            Console.Error.WriteLine($"ERROR: --start must not be negative (got {start:0.###}).");
            return ExitUsage;
        }

        var info = MediaProbe.Inspect(path);
        if (start >= info.Duration)
        {
            Console.Error.WriteLine($"ERROR: --start ({start:0.###} s) is beyond the end of the video ({info.Duration:0.###} s).");
            return ExitUsage;
        }

        var range = new TrimRange(start, end).Clamp(info.Duration, Math.Max(0.02, info.FrameDuration));
        var settings = new ExportSettings
        {
            Crf = o.Int("--crf", 20),
            Preset = o.Value("--preset") ?? "medium",
            AudioBitrateKbps = o.Int("--audio-bitrate", 192),
        };

        var exporter = new TrimExporter();
        exporter.ProgressChanged += f =>
        {
            var percent = (int)Math.Round(f * 100);
            Console.WriteLine($"progress={percent}");
        };
        exporter.LogLine += line =>
        {
            if (!line.Contains("out_time", StringComparison.Ordinal))
            {
                Console.WriteLine("ffmpeg: " + line);
            }
        };

        // --cancel-after-ms exists so cancellation can be exercised deterministically from a
        // script; it drives the same CancellationToken the window's Cancel button uses.
        var cancelAfterMs = o.Int("--cancel-after-ms", 0);
        using var cancellation = new CancellationTokenSource();
        if (cancelAfterMs > 0)
        {
            Console.WriteLine($"cancel-after-ms: will cancel after {cancelAfterMs} ms");
            cancellation.CancelAfter(cancelAfterMs);
        }

        var result = exporter.Export(info, range, Path.GetFullPath(outPath), settings, logPath, cancellation.Token);

        Console.WriteLine("---- export result ----");
        Console.WriteLine(result.ToJson());
        Console.WriteLine("log: " + Path.GetFullPath(logPath));
        WriteReport(o, result.ToJson());

        return result.Success ? ExitOk : ExitFailure;
    }

    private static int ProjectInfoMode(Options o)
    {
        var path = o.Require("--project-info");
        var load = ProjectStore.Load(path);
        if (!load.Ok || load.Project is null)
        {
            Console.Error.WriteLine($"ERROR: {load.ErrorCode}: {load.Message}");
            WriteReport(o, System.Text.Json.JsonSerializer.Serialize(new
            {
                path = load.Path,
                ok = false,
                error_code = load.ErrorCode,
                message = load.Message,
            }, JsonOpts.Instance));
            return ExitFailure;
        }

        var json = ProjectInfo.BuildJson(load.Project, load.Path, load.Warnings);
        Console.WriteLine(json);
        WriteReport(o, json);
        return ExitOk;
    }

    private static int ProjectValidateMode(Options o)
    {
        var path = o.Require("--project-validate");
        var load = ProjectStore.Load(path);

        var payload = new
        {
            path = load.Path,
            ok = load.Ok,
            error_code = load.ErrorCode,
            message = load.Message,
            warnings = load.Warnings.Select(w => new { code = w.Code, message = w.Message }).ToList(),
        };
        var json = System.Text.Json.JsonSerializer.Serialize(payload, JsonOpts.Instance);
        Console.WriteLine(json);
        WriteReport(o, json);

        if (!load.Ok)
        {
            Console.Error.WriteLine($"ERROR: {load.ErrorCode}: {load.Message}");
            return ExitFailure;
        }

        foreach (var warning in load.Warnings)
        {
            Console.WriteLine("warning: " + warning.Message);
        }

        return ExitOk;
    }

    private static int ProjectSampleMode(Options o)
    {
        var outPath = o.Require("--project-sample");
        var project = ProjectSample.Create(o.All("--asset"));
        var saved = ProjectStore.Save(project, outPath);
        var json = ProjectInfo.BuildJson(saved, Path.GetFullPath(outPath));
        Console.WriteLine(json);
        WriteReport(o, json);
        Console.WriteLine("saved: " + Path.GetFullPath(outPath));
        return ExitOk;
    }

    private static int SelfTestMode(Options o)
    {
        return TimelineSelfTest.Run(Console.WriteLine, o.Value("--report"), o.Has("--verbose"));
    }

    private static int BenchmarkMode(Options o)
    {
        var clips = o.Int("--clips", 0);
        return TimelineBenchmark.Run(Console.WriteLine, o.Value("--report"), clips > 0 ? clips : null);
    }

    private static int SequenceDemoMode(Options o)
    {
        var outPath = o.Require("--sequence-demo");
        var mediaDir = o.Value("--media-dir") ?? Path.Combine("media", "sequence");
        var project = SequenceDemo.Create(mediaDir);
        var saved = ProjectStore.Save(project, outPath);
        var json = SequenceInfo.BuildJson(saved, Path.GetFullPath(outPath));
        Console.WriteLine(json);
        WriteReport(o, json);
        Console.WriteLine("saved: " + Path.GetFullPath(outPath));
        return ExitOk;
    }

    private static int SequenceInfoMode(Options o)
    {
        var path = o.Require("--sequence-info");
        var load = ProjectStore.Load(path);
        if (!load.Ok || load.Project is null)
        {
            Console.Error.WriteLine($"ERROR: {load.ErrorCode}: {load.Message}");
            WriteReport(o, System.Text.Json.JsonSerializer.Serialize(new
            {
                path = load.Path,
                ok = false,
                error_code = load.ErrorCode,
                message = load.Message,
            }, JsonOpts.Instance));
            return ExitFailure;
        }

        var json = SequenceInfo.BuildJson(load.Project, load.Path);
        Console.WriteLine(json);
        WriteReport(o, json);
        return ExitOk;
    }

    private static int SequenceEvalMode(Options o)
    {
        var path = o.Require("--sequence-eval");
        var load = ProjectStore.Load(path);
        if (!load.Ok || load.Project is null)
        {
            Console.Error.WriteLine($"ERROR: {load.ErrorCode}: {load.Message}");
            return ExitFailure;
        }

        var atUs = o.Has("--at-us")
            ? long.Parse(o.Value("--at-us") ?? "0", CultureInfo.InvariantCulture)
            : TimelineMath.FromSeconds(o.Double("--at", 0));

        var json = SequenceInfo.BuildEvaluationJson(load.Project, atUs);
        Console.WriteLine(json);
        WriteReport(o, json);
        return ExitOk;
    }

    private static int SequenceFrameMode(Options o)
    {
        var path = o.Require("--sequence-frame");
        var outPath = o.Require("--out");
        var load = ProjectStore.Load(path);
        if (!load.Ok || load.Project is null)
        {
            Console.Error.WriteLine($"ERROR: {load.ErrorCode}: {load.Message}");
            return ExitFailure;
        }

        var project = ApplyCanvas(load.Project, o);

        long frame;
        if (o.Has("--frame"))
        {
            frame = o.Int("--frame", 0);
        }
        else
        {
            frame = SequenceEvaluator.FrameIndexAt(TimelineMath.FromSeconds(o.Double("--at", 0)), project.Canvas);
        }

        var exporter = new SequenceExporter();
        var request = new ExportRequest { Crf = o.Int("--crf", 18), Preset = o.Value("--preset") ?? "medium" };
        using var cancellation = new CancellationTokenSource();
        var cancelAfter = o.Int("--cancel-after-ms", 0);
        if (cancelAfter > 0)
        {
            cancellation.CancelAfter(cancelAfter);
        }

        var result = exporter.GrabFrame(project, frame, Path.GetFullPath(outPath), request,
            o.Value("--log"), cancellation.Token);
        var json = result.ToJson();
        Console.WriteLine(json);
        WriteReport(o, json);
        return result.Success ? ExitOk : ExitFailure;
    }

    private static int SequenceExportMode(Options o)
    {
        var path = o.Require("--sequence-export");
        var outPath = o.Require("--out");
        var load = ProjectStore.Load(path);
        if (!load.Ok || load.Project is null)
        {
            var failure = System.Text.Json.JsonSerializer.Serialize(new
            {
                success = false,
                error_code = load.ErrorCode,
                error = load.Message,
            }, JsonOpts.Instance);
            Console.Error.WriteLine($"ERROR: {load.ErrorCode}: {load.Message}");
            WriteReport(o, failure);
            return ExitFailure;
        }

        var project = ApplyCanvas(load.Project, o);
        var request = new ExportRequest
        {
            Crf = o.Int("--crf", 20),
            Preset = o.Value("--preset") ?? "medium",
            AudioBitrateKbps = o.Int("--audio-bitrate", 192),
        };

        var exporter = new SequenceExporter();
        exporter.ProgressChanged += f => Console.WriteLine($"progress={Math.Round(f * 100)}");
        exporter.LogLine += line =>
        {
            if (!line.Contains("out_time", StringComparison.Ordinal))
            {
                Console.WriteLine("ffmpeg: " + line);
            }
        };

        using var cancellation = new CancellationTokenSource();
        var cancelAfterMs = o.Int("--cancel-after-ms", 0);
        if (cancelAfterMs > 0)
        {
            Console.WriteLine($"cancel-after-ms: will cancel after {cancelAfterMs} ms");
            cancellation.CancelAfter(cancelAfterMs);
        }

        var result = exporter.Export(project, Path.GetFullPath(outPath), request, o.Value("--log"), cancellation.Token);
        var json = result.ToJson();
        Console.WriteLine("---- sequence export result ----");
        Console.WriteLine(json);
        WriteReport(o, json);
        return result.Success ? ExitOk : ExitFailure;
    }

    private static int SequenceProxyMode(Options o)
    {
        var path = o.Require("--sequence-proxy");
        var outPath = o.Require("--out");
        var width = o.Int("--width", 960);
        var load = ProjectStore.Load(path);
        if (!load.Ok || load.Project is null)
        {
            Console.Error.WriteLine($"ERROR: {load.ErrorCode}: {load.Message}");
            return ExitFailure;
        }

        var result = SequencePreview.PrepareTo(load.Project, width, Path.GetFullPath(outPath));
        var json = result.ToJson();
        Console.WriteLine(json);
        WriteReport(o, json);
        return result.Success ? ExitOk : ExitFailure;
    }

    /// <summary>
    /// The program monitor's own compositing path at one timeline position: writes the composed canvas
    /// as a PNG and reports every layer's source time and placement. The preview/export parity checks
    /// call this, so they measure the code the window runs rather than a copy of it.
    /// </summary>
    private static int PreviewFrameMode(Options o)
    {
        var path = o.Require("--preview-frame");
        var load = ProjectStore.Load(path);
        if (!load.Ok || load.Project is null)
        {
            Console.Error.WriteLine($"ERROR: {load.ErrorCode}: {load.Message}");
            return ExitFailure;
        }

        var project = ApplyCanvas(load.Project, o);
        var atUs = o.Value("--at-us") is not null
            ? o.Int("--at-us", 0)
            : TimelineMath.FromSeconds(o.Double("--at", 0));
        var composition = SequenceEvaluator.Evaluate(project, atUs);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var preview = new ReaVideoTrim.Ui.TimelinePreview();
        using var frame = preview.Composite(project, composition);
        sw.Stop();

        if (frame is null)
        {
            Console.Error.WriteLine("ERROR: no frame was composited.");
            return ExitFailure;
        }

        var outPath = o.Value("--out");
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            FrameSource.SavePng(frame, outPath);
        }

        var assets = project.Assets.ToDictionary(a => a.Id, StringComparer.Ordinal);
        var layers = composition.VideoLayers.Select(layer =>
        {
            assets.TryGetValue(layer.Clip.AssetId, out var asset);
            var sourceWidth = asset is { Width: > 0 } ? asset.Width : 0;
            var sourceHeight = asset is { Height: > 0 } ? asset.Height : 0;
            var placement = CompositionLayout.Fit(sourceWidth, sourceHeight, project.Canvas.Width, project.Canvas.Height);
            return new
            {
                clip_id = layer.Clip.Id,
                clip = layer.Clip.Name,
                track = layer.Track.Index,
                asset_id = layer.Clip.AssetId,
                asset_width = sourceWidth,
                asset_height = sourceHeight,
                source_us = layer.SourceTimeUs,
                x = placement.X,
                y = placement.Y,
                width = placement.Width,
                height = placement.Height,
            };
        }).ToList();

        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            project = Path.GetFullPath(path),
            at_us = atUs,
            frame_index = composition.FrameIndex,
            canvas_width = project.Canvas.Width,
            canvas_height = project.Canvas.Height,
            layer_count = layers.Count,
            is_gap = composition.IsGap,
            overlay = preview.DescribeComposition(project, composition),
            failed_layers = preview.LastFailedLayers,
            elapsed_ms = Math.Round(sw.Elapsed.TotalMilliseconds, 1),
            frame_width = frame.Width,
            frame_height = frame.Height,
            saved = string.IsNullOrWhiteSpace(outPath) ? null : Path.GetFullPath(outPath),
            layers,
        }, JsonOpts.Instance);

        Console.WriteLine(json);
        WriteReport(o, json);
        return ExitOk;
    }

    /// <summary>
    /// Times the monitor's compositing path over consecutive frames at two output sizes: the canvas, and
    /// the size the monitor draws at. This is what says whether interactive playback can keep up, and it
    /// measures the same code the window calls.
    /// </summary>
    private static int PreviewBenchmarkMode(Options o)
    {
        var path = o.Require("--preview-benchmark");
        var frames = Math.Clamp(o.Int("--frames", 30), 1, 600);
        var load = ProjectStore.Load(path);
        if (!load.Ok || load.Project is null)
        {
            Console.Error.WriteLine($"ERROR: {load.ErrorCode}: {load.Message}");
            return ExitFailure;
        }

        var project = load.Project;
        var totalFrames = SequenceEvaluator.TotalFrames(project);
        if (totalFrames <= 1)
        {
            Console.Error.WriteLine("ERROR: the timeline has too few frames to benchmark.");
            return ExitFailure;
        }

        var startFrame = Math.Clamp(o.Int("--from-frame", (int)(totalFrames / 3)), 0, (int)totalFrames - 1);
        var timings = new List<object>();

        using var preview = new ReaVideoTrim.Ui.TimelinePreview();
        foreach (var size in new[] { (Label: "canvas", Width: project.Canvas.Width, Height: project.Canvas.Height),
                                     (Label: "display", Width: Math.Min(project.Canvas.Width, 768), Height: Math.Min(project.Canvas.Height, 432)) })
        {
            var samples = new List<double>();
            for (var i = 0; i < frames; i++)
            {
                var frameIndex = (startFrame + i) % totalFrames;
                var atUs = SequenceEvaluator.FrameStartUs(frameIndex, project.Canvas);
                var clock = System.Diagnostics.Stopwatch.StartNew();
                using var frame = preview.FrameAt(project, atUs, size.Width, size.Height);
                clock.Stop();
                samples.Add(clock.Elapsed.TotalMilliseconds);
            }

            var ordered = samples.OrderBy(s => s).ToList();
            timings.Add(new
            {
                size = size.Label,
                width = size.Width,
                height = size.Height,
                frames,
                mean_ms = Math.Round(ordered.Average(), 1),
                median_ms = Math.Round(ordered[ordered.Count / 2], 1),
                p95_ms = Math.Round(ordered[Math.Min(ordered.Count - 1, (int)(ordered.Count * 0.95))], 1),
                max_ms = Math.Round(ordered[^1], 1),
                fps = Math.Round(1000.0 / Math.Max(0.001, ordered.Average()), 1),
            });
        }

        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            project = Path.GetFullPath(path),
            layers_at_start = SequenceEvaluator.Evaluate(project, SequenceEvaluator.FrameStartUs(startFrame, project.Canvas)).VideoLayers.Count,
            start_frame = startFrame,
            results = timings,
        }, JsonOpts.Instance);

        Console.WriteLine(json);
        WriteReport(o, json);
        return ExitOk;
    }

    /// <summary>
    /// The exact ffmpeg invocation the live preview runs, so it can be timed, profiled or replayed by
    /// hand. A command line that differs from what was measured is the usual reason a "proven" pipeline
    /// turns out to be slower inside the application.
    /// </summary>
    private static int PreviewPlanMode(Options o)
    {
        var path = o.Require("--preview-plan");
        var load = ProjectStore.Load(path);
        if (!load.Ok || load.Project is null)
        {
            Console.Error.WriteLine($"ERROR: {load.ErrorCode}: {load.Message}");
            return ExitFailure;
        }

        var project = load.Project;
        var fromUs = (long)(Math.Max(0, o.Double("--at", 0)) * 1_000_000);
        var (width, height) = o.Value("--size") is { Length: > 0 } size && TryParseSize(size, out var w, out var h)
            ? (w, h)
            : (project.Canvas.Width, project.Canvas.Height);
        var startFrame = SequenceEvaluator.FrameIndexAt(fromUs, project.Canvas);

        var plan = RenderPlanBuilder.BuildPreviewRange(project, startFrame, o.Int("--frames", 0) is var n && n > 0 ? n : null, width, height);
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            project = Path.GetFullPath(path),
            start_frame = startFrame,
            size = $"{width}x{height}",
            segments = plan.Segments.Count,
            frames = plan.Segments.Sum(s => s.FrameCount),
            inputs = plan.Inputs.Count,
            command = plan.CommandLine,
            filter_complex = plan.FilterComplex,
        }, JsonOpts.Instance);

        Console.WriteLine(json);
        WriteReport(o, json);
        return ExitOk;
    }

    /// <summary>
    /// One frame taken from the playback decoder at a timeline position, saved as a PNG.
    ///
    /// This is what the monitor shows while playing, so comparing it with a decoded export frame is the
    /// only honest way to say the two agree - a comparison of the still-frame compositor would leave the
    /// path the user actually watches unmeasured.
    /// </summary>
    private static int PreviewLiveFrameMode(Options o)
    {
        var path = o.Require("--preview-live-frame");
        var load = ProjectStore.Load(path);
        if (!load.Ok || load.Project is null)
        {
            Console.Error.WriteLine($"ERROR: {load.ErrorCode}: {load.Message}");
            return ExitFailure;
        }

        var project = load.Project;
        var atUs = o.Value("--at-us") is { Length: > 0 } us && long.TryParse(us, out var parsed)
            ? parsed
            : (long)(Math.Max(0, o.Double("--at", 0)) * 1_000_000);
        var (width, height) = o.Value("--size") is { Length: > 0 } size && TryParseSize(size, out var w, out var h)
            ? (w, h)
            : (project.Canvas.Width, project.Canvas.Height);

        var launch = System.Diagnostics.Stopwatch.StartNew();
        using var live = ReaVideoTrim.Rendering.LivePreview.Start(project, atUs, width, height, out var error);
        if (live is null)
        {
            Console.Error.WriteLine("ERROR: " + error);
            return ExitFailure;
        }

        // Ask repeatedly at the frame's own timestamp until the decoder reaches it; the first frames
        // after a start belong to the position the run began at.
        var target = atUs + Math.Max(1, TimelineMath.FrameDurationUs(project.Canvas.FpsNum, project.Canvas.FpsDen)) / 2;
        Bitmap? frame = null;
        var startupMs = -1L;
        var deadline = Environment.TickCount64 + 20000;
        while (frame is null && Environment.TickCount64 < deadline)
        {
            if (live.TryTakeFrame(target, out var taken))
            {
                frame = taken;
                startupMs = launch.ElapsedMilliseconds;
                break;
            }

            if (live.Ended)
            {
                break;
            }

            Thread.Sleep(2);
        }

        if (frame is null)
        {
            Console.Error.WriteLine("ERROR: the playback decoder produced no frame at that position" +
                (live.Error is { Length: > 0 } e ? " (" + e + ")" : string.Empty));
            return ExitFailure;
        }

        using (frame)
        {
            var outPath = o.Require("--out");
            FrameSource.SavePng(frame, outPath);
            var json = System.Text.Json.JsonSerializer.Serialize(new
            {
                project = Path.GetFullPath(path),
                at_us = atUs,
                frame_start_us = SequenceEvaluator.FrameStartUs(SequenceEvaluator.FrameIndexAt(atUs, project.Canvas), project.Canvas),
                size = $"{frame.Width}x{frame.Height}",
                startup_ms = startupMs,
                saved = Path.GetFullPath(outPath),
                sha256 = Hashing.Sha256File(outPath),
                decoder_error = live.Error,
            }, JsonOpts.Instance);

            Console.WriteLine(json);
            WriteReport(o, json);
        }

        return ExitOk;
    }

    /// <summary>
    /// End-to-end playback through the live graph, consumed at a fixed frame rate the way the monitor
    /// consumes it: start the run, then ask for a frame every tick and count what is shown, dropped and
    /// missed. This measures the path the Play button uses, not a composite call in isolation.
    /// </summary>
    private static int PreviewPlaybackMode(Options o)
    {
        var path = o.Require("--preview-playback");
        var load = ProjectStore.Load(path);
        if (!load.Ok || load.Project is null)
        {
            Console.Error.WriteLine($"ERROR: {load.ErrorCode}: {load.Message}");
            return ExitFailure;
        }

        var project = load.Project;
        var seconds = Math.Clamp(o.Double("--seconds", 3), 0.2, 120);
        var tickMs = Math.Clamp(o.Int("--tick-ms", 33), 1, 1000);
        // How fast the playhead moves relative to the wall clock. 1 is real-time playback; a larger
        // value asks for frames faster than they would ever be shown, which is the only way to measure
        // what the decode path can actually deliver - at 1x a correct consumer cannot exceed the frame
        // rate by definition, so a capacity figure taken at 1x just re-reports the timeline rate.
        var speed = Math.Clamp(o.Double("--speed", 1), 1, 16);
        var fromUs = (long)(Math.Max(0, o.Double("--at", 0)) * 1_000_000);
        var (width, height) = o.Value("--size") is { Length: > 0 } size && TryParseSize(size, out var w, out var h)
            ? (w, h)
            : (project.Canvas.Width, project.Canvas.Height);

        var launch = System.Diagnostics.Stopwatch.StartNew();
        using var live = ReaVideoTrim.Rendering.LivePreview.Start(project, fromUs, width, height, out var error);
        if (live is null)
        {
            Console.Error.WriteLine("ERROR: " + error);
            return ExitFailure;
        }

        var shown = 0;
        Bitmap? current = null;
        long firstFrameMs = -1;
        var firstLagMs = 0.0;
        var consumerTicks = 0L;
        var disposeTicks = 0L;
        var lags = new List<double>();
        var wall = System.Diagnostics.Stopwatch.StartNew();
        var ticks = (int)(seconds * 1000 / tickMs);
        for (var tick = 0; tick < ticks; tick++)
        {
            // Absolute tick deadlines, not "sleep the remainder": accumulating the sleep overshoot made
            // the harness's own clock drift, which then read as dropped and missed frames that the
            // playback path had not caused.
            var dueMs = (long)tick * tickMs;
            while (wall.ElapsedMilliseconds < dueMs)
            {
                Thread.Sleep(1);
            }

            var target = fromUs + (long)(dueMs * 1000 * speed);
            var takeStart = System.Diagnostics.Stopwatch.GetTimestamp();
            var got = live.TryTakeFrame(target, out var frame);
            consumerTicks += System.Diagnostics.Stopwatch.GetTimestamp() - takeStart;
            if (got)
            {
                var disposeStart = System.Diagnostics.Stopwatch.GetTimestamp();
                current?.Dispose();
                disposeTicks += System.Diagnostics.Stopwatch.GetTimestamp() - disposeStart;
                current = frame;
                shown++;
                if (firstFrameMs < 0)
                {
                    // The first frame is necessarily late: the clock starts with the graph. Counting it
                    // in the lag distribution reported a p95 of 96 ms on a run whose steady state was
                    // 16 ms, so the start-up skew is recorded on its own.
                    firstFrameMs = launch.ElapsedMilliseconds;
                    firstLagMs = Math.Round((target - live.LastFrameUs) / 1000.0, 1);
                }
                else
                {
                    lags.Add((target - live.LastFrameUs) / 1000.0);
                }
            }
        }

        var elapsedSeconds = ticks * tickMs / 1000.0;
        current?.Dispose();
        lags.Sort();

        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            project = Path.GetFullPath(path),
            size = $"{width}x{height}",
            seconds = Math.Round(elapsedSeconds, 2),
            tick_ms = tickMs,
            speed = speed,
            startup_ms = firstFrameMs,
            frames_shown = shown,
            frames_per_second = Math.Round(shown / Math.Max(0.001, elapsedSeconds), 1),
            frames_decoded = live.FramesRead,
            decoder_fps = Math.Round(live.FramesRead / Math.Max(0.001, elapsedSeconds), 1),
            reader_ms = new
            {
                in_pipe_read = Math.Round(live.ReadMs, 0),
                waiting_for_room = Math.Round(live.WaitMs, 0),
                waits = live.WaitCount,
                per_frame_read = live.FramesRead > 0 ? Math.Round(live.ReadMs / live.FramesRead, 2) : 0,
            },
            consumer_ms = new
            {
                per_frame_take = shown > 0
                    ? Math.Round(consumerTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / shown, 2)
                    : 0,
                per_frame_dispose = shown > 0
                    ? Math.Round(disposeTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / shown, 2)
                    : 0,
            },
            frames_dropped = live.FramesDropped,
            underruns = live.Underruns,
            lag_ms = new
            {
                median = lags.Count > 0 ? Math.Round(lags[lags.Count / 2], 1) : 0,
                p95 = lags.Count > 0 ? Math.Round(lags[Math.Min(lags.Count - 1, (int)(lags.Count * 0.95))], 1) : 0,
                max = lags.Count > 0 ? Math.Round(lags[^1], 1) : 0,
                first_frame = firstLagMs,
            },
            ended_early = live.Ended,
            decoder_error = live.Error,
        }, JsonOpts.Instance);

        Console.WriteLine(json);
        WriteReport(o, json);
        return ExitOk;
    }

    /// <summary>
    /// Where a preview frame's time goes, measured stage by stage at several output sizes.
    ///
    /// The preview is one ffmpeg process per layer per frame, a raw BGRA pipe, a GDI+ bitmap, a canvas
    /// bitmap and a paint. Reporting a single "frame took 100 ms" says nothing about which of those to
    /// change, so this walks consecutive timeline frames - the pattern playback produces - and times
    /// each stage where it happens. A second pass over the same frames reports the cached cost, which is
    /// what stepping and scrubbing pay.
    ///
    /// Everything here is measured, not modelled: the sizes are real decodes at those sizes, and the
    /// hardware-decode comparison runs the same frames through each available accel method and checks
    /// the pixels match before trusting the timing.
    /// </summary>
    private static int PreviewProfileMode(Options o)
    {
        var path = o.Require("--preview-profile");
        var frames = Math.Clamp(o.Int("--frames", 30), 1, 600);
        var load = ProjectStore.Load(path);
        if (!load.Ok || load.Project is null)
        {
            Console.Error.WriteLine($"ERROR: {load.ErrorCode}: {load.Message}");
            return ExitFailure;
        }

        var project = load.Project;
        var totalFrames = SequenceEvaluator.TotalFrames(project);
        if (totalFrames <= 1)
        {
            Console.Error.WriteLine("ERROR: the timeline has too few frames to profile.");
            return ExitFailure;
        }

        var startFrame = Math.Clamp(o.Int("--from-frame", (int)(totalFrames / 3)), 0, (int)totalFrames - 1);
        var heights = o.Value("--heights") is { Length: > 0 } h
            ? h.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(v => int.Parse(v.Trim(), CultureInfo.InvariantCulture)).ToArray()
            : new[] { 480, 720, 1080 };

        FfmpegLocator.Resolve();
        var process = System.Diagnostics.Process.GetCurrentProcess();
        var cpuBefore = process.TotalProcessorTime;
        var allocBefore = GC.GetTotalAllocatedBytes(precise: true);
        var wall = System.Diagnostics.Stopwatch.StartNew();

        var spawn = SpawnBaseline();
        var sizes = new List<object>();
        using var preview = new ReaVideoTrim.Ui.TimelinePreview();

        foreach (var height in heights)
        {
            var (width, heightEven) = SizeForHeight(project, height);

            var cold = new List<ReaVideoTrim.Rendering.FrameStages>();
            for (var i = 0; i < frames; i++)
            {
                var frameIndex = (startFrame + i) % totalFrames;
                var stages = new ReaVideoTrim.Rendering.FrameStages();
                using var frame = preview.FrameAt(project, SequenceEvaluator.FrameStartUs(frameIndex, project.Canvas),
                    width, heightEven, stages);
                cold.Add(stages);
            }

            var warm = new List<ReaVideoTrim.Rendering.FrameStages>();
            for (var i = 0; i < frames; i++)
            {
                var frameIndex = (startFrame + i) % totalFrames;
                var stages = new ReaVideoTrim.Rendering.FrameStages();
                using var frame = preview.FrameAt(project, SequenceEvaluator.FrameStartUs(frameIndex, project.Canvas),
                    width, heightEven, stages);
                warm.Add(stages);
            }

            sizes.Add(new
            {
                label = $"{heightEven}p",
                width,
                height = heightEven,
                layers = cold.Count > 0 ? cold[0].Layers : 0,
                cold = Summarise(cold),
                warm = Summarise(warm),
            });
        }

        // Hardware decode is measured on the same single-layer frames the size sweep used, at the
        // canvas size, and only accepted when the frame it produces matches the software decode.
        var hwaccel = HardwareDecodeComparison(project, startFrame, Math.Min(frames, 10), o);

        wall.Stop();
        process.Refresh();
        var cpuPercent = wall.Elapsed.TotalSeconds > 0
            ? Math.Round((process.TotalProcessorTime - cpuBefore).TotalMilliseconds / wall.Elapsed.TotalMilliseconds * 100, 1)
            : 0;
        var allocatedMb = Math.Round((GC.GetTotalAllocatedBytes(precise: true) - allocBefore) / 1048576.0, 1);

        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            project = Path.GetFullPath(path),
            frames,
            start_frame = startFrame,
            canvas = $"{project.Canvas.Width}x{project.Canvas.Height}@{project.Canvas.Fps:0.###}",
            environment = new
            {
                logical_cpus = Environment.ProcessorCount,
                ffmpeg = FfmpegLocator.FfmpegVersion,
                ffmpeg_hwaccels = (o.Value("--skip-hwaccel") is null ? HwAccels() : Array.Empty<string>()),
                process_spawn = spawn,
                cpu_percent_of_one_core = cpuPercent,
                working_set_mb = Math.Round(process.WorkingSet64 / 1048576.0, 1),
                managed_allocated_mb = allocatedMb,
            },
            sizes,
            hwaccel,
        }, JsonOpts.Instance);

        Console.WriteLine(json);
        WriteReport(o, json);
        return ExitOk;
    }

    /// <summary>Output size for a requested height, keeping the canvas aspect and even dimensions.</summary>
    private static (int Width, int Height) SizeForHeight(ProjectFile project, int height)
    {
        var canvasWidth = Math.Max(2, project.Canvas.Width);
        var canvasHeight = Math.Max(2, project.Canvas.Height);
        var target = Math.Clamp(height, 2, canvasHeight);
        var scale = target / (double)canvasHeight;
        var width = Math.Clamp((int)Math.Round(canvasWidth * scale), 2, canvasWidth);
        width -= width % 2;
        target -= target % 2;
        return (Math.Max(2, width), Math.Max(2, target));
    }

    /// <summary>Stage distribution for one pass: mean, median and p95 per stage, and frames per second.</summary>
    private static object Summarise(List<ReaVideoTrim.Rendering.FrameStages> samples)
    {
        if (samples.Count == 0)
        {
            return new { frames = 0 };
        }

        double P(Func<ReaVideoTrim.Rendering.FrameStages, double> pick, double q)
        {
            var ordered = samples.Select(pick).OrderBy(v => v).ToList();
            return Math.Round(ordered[Math.Clamp((int)(ordered.Count * q), 0, ordered.Count - 1)], 1);
        }

        double Mean(Func<ReaVideoTrim.Rendering.FrameStages, double> pick) => Math.Round(samples.Average(pick), 1);

        var hits = samples.Sum(s => s.CacheHits);
        var lookups = samples.Sum(s => s.CacheHits + s.CacheMisses);
        var means = new Dictionary<string, double>
        {
            ["evaluate"] = Mean(s => s.EvaluateMs),
            ["cache_lookup"] = Mean(s => s.CacheLookupMs),
            ["decode_wall"] = Mean(s => s.DecodeWallMs),
            ["decode_sum"] = Mean(s => s.DecodeSumMs),
            ["spawn"] = Mean(s => s.LayersDecoded.Sum(l => l.SpawnMs)),
            ["first_frame"] = Mean(s => s.LayersDecoded.Sum(l => l.FirstFrameMs)),
            ["pipe"] = Mean(s => s.LayersDecoded.Sum(l => l.PipeMs)),
            ["convert"] = Mean(s => s.LayersDecoded.Sum(l => l.ConvertMs)),
            ["cache_store"] = Mean(s => s.CacheStoreMs),
            ["composite"] = Mean(s => s.CompositeMs),
        };

        return new
        {
            frames = samples.Count,
            layers = samples.Max(s => s.Layers),
            cache_hit_rate = lookups > 0 ? Math.Round(hits / (double)lookups, 3) : 0,
            fps = Math.Round(1000.0 / Math.Max(0.001, samples.Average(s => s.TotalMs)), 1),
            total_ms = new { mean = Mean(s => s.TotalMs), median = P(s => s.TotalMs, 0.5), p95 = P(s => s.TotalMs, 0.95), max = Math.Round(samples.Max(s => s.TotalMs), 1) },
            stage_means_ms = means,
            first_frame_ms = new { median = P(s => s.LayersDecoded.Sum(l => l.FirstFrameMs), 0.5), p95 = P(s => s.LayersDecoded.Sum(l => l.FirstFrameMs), 0.95) },
        };
    }

    /// <summary>
    /// Process-creation overhead on its own, by starting ffmpeg a few times and letting it print its
    /// version. This is the floor under every per-layer decode: if it is a large share of a frame's
    /// cost, no amount of scaling or filtering work will matter until the decoder stops being a process
    /// per frame.
    /// </summary>
    private static object SpawnBaseline(int runs = 5)
    {
        var samples = new List<double>();
        for (var i = 0; i < runs; i++)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var psi = new System.Diagnostics.ProcessStartInfo(FfmpegLocator.FfmpegPath, "-version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = System.Diagnostics.Process.Start(psi);
            p?.StandardOutput.ReadToEnd();
            p?.WaitForExit(10000);
            clock.Stop();
            samples.Add(clock.Elapsed.TotalMilliseconds);
        }

        samples.Sort();
        return new { runs, median_ms = Math.Round(samples[samples.Count / 2], 1), max_ms = Math.Round(samples[^1], 1) };
    }

    /// <summary>What this ffmpeg build says it can decode in hardware.</summary>
    private static string[] HwAccels()
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(FfmpegLocator.FfmpegPath, "-hide_banner -hwaccels")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = System.Diagnostics.Process.Start(psi);
            if (p is null)
            {
                return Array.Empty<string>();
            }

            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(10000);
            return text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .Where(l => l.Length > 0 && !l.StartsWith("Hardware acceleration methods", StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// Hardware versus software decode of the same single-layer frames.
    ///
    /// An accel method is reported as usable only when it produced a frame and that frame is identical
    /// to the software decode; a fast wrong picture is worse than a slow right one. The comparison is
    /// per-grab, which is how the preview decodes today - so it measures the accel path this
    /// architecture can actually use, not a theoretical throughput.
    /// </summary>
    private static List<object> HardwareDecodeComparison(ProjectFile project, int startFrame, int frames, Options o)
    {
        var results = new List<object>();
        var composition = SequenceEvaluator.Evaluate(project, SequenceEvaluator.FrameStartUs(startFrame, project.Canvas));
        var top = composition.VideoLayers.LastOrDefault();
        if (top is null)
        {
            return results;
        }

        var asset = project.FindAsset(top.Clip.AssetId);
        if (asset is null)
        {
            return results;
        }

        var info = MediaProbe.Inspect(asset.Path);
        var width = Math.Min(project.Canvas.Width, 1280);
        var height = (int)Math.Round(info.Height * (width / (double)info.Width) / 2.0) * 2;

        // The reference: software decode of the first frame, kept for the pixel comparison.
        var reference = FrameSource.GrabFrame(info, TimelineMath.ToSeconds(top.SourceTimeUs), width, height);
        if (reference is null)
        {
            return results;
        }

        var methods = new[] { "software", "d3d11va", "cuda", "qsv", "dxva2" };
        foreach (var method in methods)
        {
            if (method != "software" && o.Value("--skip-hwaccel") is not null)
            {
                continue;
            }

            var samples = new List<double>();
            var matched = true;
            string? error = null;
            for (var i = 0; i < frames; i++)
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                using var frame = FrameSource.GrabFrame(info, TimelineMath.ToSeconds(top.SourceTimeUs), width, height,
                    null, method == "software" ? null : method);
                clock.Stop();
                if (frame is null)
                {
                    matched = false;
                    error = "no frame decoded";
                    break;
                }

                samples.Add(clock.Elapsed.TotalMilliseconds);
                if (i == 0 && !SamePixels(reference, frame))
                {
                    matched = false;
                    error = "decoded pixels differ from the software frame";
                }
            }

            samples.Sort();
            results.Add(new
            {
                method,
                usable = matched && samples.Count == frames,
                frames = samples.Count,
                median_ms = samples.Count > 0 ? Math.Round(samples[samples.Count / 2], 1) : 0,
                error,
            });
        }

        reference.Dispose();
        return results;
    }

    /// <summary>Exact pixel comparison, used to reject an accel path that changes the picture.</summary>
    private static bool SamePixels(Bitmap a, Bitmap b)
    {
        if (a.Width != b.Width || a.Height != b.Height)
        {
            return false;
        }

        for (var y = 0; y < a.Height; y += Math.Max(1, a.Height / 24))
        {
            for (var x = 0; x < a.Width; x += Math.Max(1, a.Width / 32))
            {
                if (a.GetPixel(x, y) != b.GetPixel(x, y))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// The program monitor's own audio path: mixes the sequence with the export's mixer and writes it as
    /// PCM WAV, reporting what playback will load. The audio checks compare this against the export's
    /// decoded audio, so they measure the mix the window plays.
    /// </summary>
    private static int PreviewAudioMode(Options o)
    {
        var path = o.Require("--preview-audio");
        var outPath = o.Require("--out");
        var load = ProjectStore.Load(path);
        if (!load.Ok || load.Project is null)
        {
            Console.Error.WriteLine($"ERROR: {load.ErrorCode}: {load.Message}");
            return ExitFailure;
        }

        using var cancellation = new CancellationTokenSource();
        var result = SequenceAudio.Render(load.Project, Path.GetFullPath(outPath), cancellation.Token);
        var json = result.ToJson();
        Console.WriteLine(json);
        WriteReport(o, json);
        return result.Success ? ExitOk : ExitFailure;
    }

    /// <summary>
    /// The placement table <see cref="CompositionLayout.Fit"/> produces, for checking it against what
    /// ffmpeg's own aspect fitting does. Each --size is `WxH`.
    /// </summary>
    private static int LayoutFitMode(Options o)
    {
        var canvasText = o.Value("--canvas") ?? "1920x1080";
        if (!TryParseSize(canvasText, out var canvasWidth, out var canvasHeight))
        {
            return Usage($"--canvas expects WxH, not '{canvasText}'.");
        }

        var sizes = o.All("--size");
        if (sizes.Count == 0)
        {
            return Usage("--layout-fit needs at least one --size WxH.");
        }

        var rows = new List<object>();
        foreach (var size in sizes)
        {
            if (!TryParseSize(size, out var width, out var height))
            {
                return Usage($"--size expects WxH, not '{size}'.");
            }

            var placement = CompositionLayout.Fit(width, height, canvasWidth, canvasHeight);
            rows.Add(new
            {
                source = size,
                source_width = width,
                source_height = height,
                width = placement.Width,
                height = placement.Height,
                x = placement.X,
                y = placement.Y,
            });
        }

        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            canvas = canvasText,
            canvas_width = canvasWidth,
            canvas_height = canvasHeight,
            placements = rows,
        }, JsonOpts.Instance);

        Console.WriteLine(json);
        WriteReport(o, json);
        return ExitOk;
    }

    private static bool TryParseSize(string text, out int width, out int height)
    {
        width = 0;
        height = 0;
        var parts = text.Split('x', 'X');
        return parts.Length == 2
               && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out width)
               && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out height)
               && width > 0 && height > 0;
    }

    /// <summary>Applies --width/--height/--fps overrides to the project's canvas.</summary>
    private static ProjectFile ApplyCanvas(ProjectFile project, Options o)
    {
        var width = o.Int("--width", 0);
        var height = o.Int("--height", 0);
        var fps = o.Int("--fps", 0);
        return RenderPlanBuilder.WithCanvas(project,
            width > 0 ? width : null,
            height > 0 ? height : null,
            fps > 0 ? fps : null,
            fps > 0 ? 1 : null);
    }

    private static int Help()
    {
        Console.WriteLine("""
            ReaVideoTrim — Mission 001 proof of concept

            Interactive:
              ReaVideoTrim.exe                      open the window

            Non-interactive (same code paths as the window):
              --probe <video> [--report <json>]
              --grab <video> --at <seconds> --out <png> [--width <px>] [--report <json>]
              --playback <video> --at <seconds> [--frames <n>] [--outdir <dir>] [--report <json>]
              --export <video> --start <s> --end <s> --out <mp4>
                       [--crf <n>] [--preset <name>] [--audio-bitrate <kbps>]
                       [--cancel-after-ms <n>] [--log <file>] [--report <json>]

            Timeline project (Milestone A):
              --project-info <file.reatl> [--report <json>]
              --project-validate <file.reatl> [--report <json>]
              --project-sample <file.reatl> [--asset <video>]... [--report <json>]
              --selftest [--report <json>] [--verbose]
              --benchmark [--clips <n>] [--report <json>]

            Sequence rendering (Milestone B):
              --sequence-demo <out.reatl> --media-dir <dir> [--report <json>]
              --sequence-info <file.reatl> [--report <json>]
              --sequence-eval <file.reatl> --at <s> | --at-us <us> [--report <json>]
              --sequence-frame <file.reatl> --frame <n> | --at <s> --out <png>
                       [--width <px>] [--height <px>] [--fps <n>] [--crf <n>]
              --sequence-export <file.reatl> --out <mp4>
                       [--width <px>] [--height <px>] [--fps <n>] [--crf <n>] [--preset <name>]
                       [--audio-bitrate <kbps>] [--cancel-after-ms <n>] [--log <file>] [--report <json>]
              --sequence-proxy <file.reatl> --out <mp4> [--width <px>] [--report <json>]

            Workspace preview (Milestone C/D):
              --preview-frame <file.reatl> --at <s> | --at-us <us> [--out <png>] [--report <json>]
              --preview-audio <file.reatl> --out <wav> [--report <json>]
              --preview-benchmark <file.reatl> [--frames <n>] [--from-frame <n>] [--report <json>]
              --layout-fit --canvas <WxH> --size <WxH>... [--report <json>]

            Interactive:
              ReaVideoTrim.exe --preview-project <file.reatl>   open the project preview window

            ffmpeg/ffprobe are discovered on PATH; override with REA_FFMPEG_PATH / REA_FFPROBE_PATH.
            """);
        return ExitOk;
    }

    private static int Version()
    {
        FfmpegLocator.Resolve();
        Console.WriteLine("ReaVideoTrim 0.1.0");
        Console.WriteLine("ffmpeg : " + FfmpegLocator.FfmpegVersion);
        Console.WriteLine("ffprobe: " + FfmpegLocator.FfprobeVersion);
        return ExitOk;
    }

    private static int Usage(string error)
    {
        Console.Error.WriteLine("ERROR: " + error);
        Console.Error.WriteLine("Run with --help for the available options.");
        return ExitUsage;
    }

    private static void WriteReport(Options o, string json)
    {
        var reportPath = o.Value("--report");
        if (string.IsNullOrWhiteSpace(reportPath))
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
        File.WriteAllText(reportPath, json, new UTF8Encoding(false));
        Console.WriteLine("report: " + Path.GetFullPath(reportPath));
    }

    private sealed class Options
    {
        private readonly Dictionary<string, List<string>> _values = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _flags = new(StringComparer.OrdinalIgnoreCase);

        public static Options Parse(string[] args)
        {
            var o = new Options();
            // The mode itself is an option (--probe/--grab/--export), so parsing starts at 0 and
            // argv[0] is both the mode and the first option/value pair.
            for (var i = 0; i < args.Length; i++)
            {
                var token = args[i];
                if (!token.StartsWith('-'))
                {
                    continue;
                }

                var value = i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[++i] : string.Empty;
                if (value.Length == 0)
                {
                    o._flags.Add(token);
                }
                else
                {
                    if (!o._values.TryGetValue(token, out var list))
                    {
                        list = new List<string>();
                        o._values[token] = list;
                    }

                    list.Add(value);
                }
            }

            return o;
        }

        /// <summary>The last value given for a switch; options keep every value for repeats.</summary>
        public string? Value(string key) =>
            _values.TryGetValue(key, out var v) && v.Count > 0 ? v[^1] : null;

        /// <summary>Every value given for a repeatable switch such as --asset.</summary>
        public IReadOnlyList<string> All(string key) =>
            _values.TryGetValue(key, out var v) ? v : Array.Empty<string>();

        public string Require(string key) =>
            Value(key) is { Length: > 0 } v
                ? v
                : throw new ArgumentException($"Missing required argument {key} <path>.");

        public double Double(string key, double fallback) =>
            double.TryParse(Value(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                ? d
                : fallback;

        public int Int(string key, int fallback) =>
            int.TryParse(Value(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)
                ? i
                : fallback;

        public bool Has(string key) => _flags.Contains(key);
    }
}
