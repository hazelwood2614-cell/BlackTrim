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
