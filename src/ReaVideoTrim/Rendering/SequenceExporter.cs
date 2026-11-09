using System.Diagnostics;
using System.Globalization;
using System.Text;
using ReaVideoTrim.Timeline;

namespace ReaVideoTrim.Rendering;

public sealed record SequenceExportResult
{
    public bool Success { get; init; }

    public int ExitCode { get; init; }

    public string OutputPath { get; init; } = string.Empty;

    public long TotalFrames { get; init; }

    public int SegmentCount { get; init; }

    public double ExpectedDurationSeconds { get; init; }

    public double ActualDurationSeconds { get; init; }

    public int Width { get; init; }

    public int Height { get; init; }

    public double FrameRate { get; init; }

    public string VideoCodec { get; init; } = string.Empty;

    public string AudioCodec { get; init; } = string.Empty;

    public long OutputBytes { get; init; }

    public double ElapsedMs { get; init; }

    public bool Validated { get; init; }

    public bool DecodeChecked { get; init; }

    public string FfmpegArguments { get; init; } = string.Empty;

    public string Error { get; init; } = string.Empty;

    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();

    public string ToJson() => System.Text.Json.JsonSerializer.Serialize(new
    {
        success = Success,
        exit_code = ExitCode,
        output = OutputPath,
        total_frames = TotalFrames,
        segments = SegmentCount,
        expected_duration_s = Math.Round(ExpectedDurationSeconds, 6),
        actual_duration_s = Math.Round(ActualDurationSeconds, 6),
        width = Width,
        height = Height,
        frame_rate = Math.Round(FrameRate, 4),
        video_codec = VideoCodec,
        audio_codec = AudioCodec,
        output_bytes = OutputBytes,
        elapsed_ms = Math.Round(ElapsedMs, 1),
        validated = Validated,
        decode_checked = DecodeChecked,
        ffmpeg_arguments = FfmpegArguments,
        error = Error,
        warnings = Warnings,
    }, JsonOpts.Instance);
}

/// <summary>
/// Renders a project with one ffmpeg invocation, then proves the file before it replaces anything.
///
/// The transaction is the same one the single-clip exporter uses, extended with an output check: the
/// render goes to a sibling temporary file, ffprobe reads it back, the whole file is decoded to prove
/// it is not corrupt, and only then is it moved onto the destination. A failed or cancelled render
/// therefore cannot destroy an existing export, and a report of success means the file was read back,
/// not merely that ffmpeg exited zero.
/// </summary>
public sealed class SequenceExporter
{
    public event Action<double>? ProgressChanged;

    public event Action<string>? LogLine;

    /// <summary>Runs the established transactional exporter off the UI thread.</summary>
    public Task<SequenceExportResult> ExportAsync(
        ProjectFile project,
        string outputPath,
        ExportRequest request,
        string? logPath,
        CancellationToken cancellation) =>
        Task.Run(() => Export(project, outputPath, request, logPath, cancellation));

    /// <summary>Renders the whole timeline. The last argument of the plan is replaced by the output path.</summary>
    public SequenceExportResult Export(
        ProjectFile project,
        string outputPath,
        ExportRequest request,
        string? logPath,
        CancellationToken cancellation)
    {
        FfmpegLocator.Resolve();

        RenderPlan plan;
        try
        {
            plan = RenderPlanBuilder.Build(project, request);
        }
        catch (RenderPlanException ex)
        {
            return new SequenceExportResult { Success = false, Error = $"{ex.Code}: {ex.Message}" };
        }

        if (cancellation.IsCancellationRequested)
        {
            return Cancelled(plan, outputPath);
        }

        var full = Path.GetFullPath(outputPath);
        var temp = BuildTempPath(full);
        var arguments = plan.Arguments.ToList();
        arguments[^1] = temp;
        var commandLine = BuildCommandLine(arguments, full);
        var result = Run(plan, arguments, commandLine, temp, logPath, cancellation);

        if (!result.Success)
        {
            TryDelete(temp);
            return result with { OutputPath = full };
        }

        if (request.ValidateOutput)
        {
            var validation = ValidateOutput(plan, temp, result);
            if (!validation.Success)
            {
                TryDelete(temp);
                return validation with { OutputPath = full };
            }

            result = validation with { OutputPath = full };
        }

        // A preview cache has no user-selected destination to preserve.  Its validated temporary
        // file is already a complete, decodable result, and keeping it avoids a replace operation
        // against an application-container cache directory.
        if (request.KeepValidatedTemporaryOutput)
        {
            var cachedBytes = new FileInfo(temp).Exists ? new FileInfo(temp).Length : 0;
            return result with { OutputPath = temp, OutputBytes = cachedBytes };
        }

        try
        {
            // The destination is replaced only now, after the file has been read back and decoded.
            // A preview cache entry can have just been released by its previous decoder.  Windows may
            // keep that handle pending briefly, so make a small, bounded retry before reporting a
            // real replacement failure.  The temporary file remains the transaction boundary.
            MoveIntoPlace(temp, full);
        }
        catch (Exception ex)
        {
            TryDelete(temp);
            return result with
            {
                Success = false,
                OutputPath = full,
                Error = "could not move the finished render into place: " + ex.Message,
            };
        }

        var bytes = new FileInfo(full).Exists ? new FileInfo(full).Length : 0;
        return result with { OutputPath = full, OutputBytes = bytes };
    }

    /// <summary>Renders exactly one frame with the export's own compositing graph.</summary>
    public SequenceExportResult GrabFrame(
        ProjectFile project,
        long frameIndex,
        string pngPath,
        ExportRequest request,
        string? logPath,
        CancellationToken cancellation)
    {
        FfmpegLocator.Resolve();

        RenderPlan plan;
        try
        {
            plan = RenderPlanBuilder.BuildFrame(project, frameIndex, request);
        }
        catch (RenderPlanException ex)
        {
            return new SequenceExportResult { Success = false, Error = $"{ex.Code}: {ex.Message}" };
        }

        var full = Path.GetFullPath(pngPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var temp = full + ".partial-" + Guid.NewGuid().ToString("N")[..8] + ".png";
        var arguments = plan.Arguments.ToList();
        arguments[^1] = temp;
        var commandLine = BuildCommandLine(arguments, full);
        var result = Run(plan, arguments, commandLine, temp, logPath, cancellation);

        if (!result.Success)
        {
            TryDelete(temp);
            return result with { OutputPath = full };
        }

        try
        {
            MoveIntoPlace(temp, full);
        }
        catch (Exception ex)
        {
            TryDelete(temp);
            return result with { Success = false, OutputPath = full, Error = "could not move the frame into place: " + ex.Message };
        }

        return result with { OutputPath = full, OutputBytes = new FileInfo(full).Length };
    }

    private SequenceExportResult Run(
        RenderPlan plan,
        List<string> arguments,
        string commandLine,
        string targetPath,
        string? logPath,
        CancellationToken cancellation)
    {
        var psi = new ProcessStartInfo(FfmpegLocator.FfmpegPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in arguments)
        {
            psi.ArgumentList.Add(a);
        }

        StreamWriter? log = null;
        var warnings = new List<string>();
        if (!string.IsNullOrWhiteSpace(logPath))
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(logPath))!);
                log = new StreamWriter(logPath, append: false, Encoding.UTF8) { AutoFlush = true };
                log.WriteLine("# project        : " + plan.Segments.Count + " segment(s), " + plan.TotalFrames + " frame(s)");
                log.WriteLine("# command        : " + commandLine);
                log.WriteLine("# ------------------------------------------------");
            }
            catch (Exception ex)
            {
                log = null;
                warnings.Add("the render log could not be written: " + ex.Message);
            }
        }

        var sw = Stopwatch.StartNew();
        var stderrTail = new Queue<string>();
        var exitCode = -1;
        var cancelled = false;

        try
        {
            using var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start ffmpeg.");
            using var cancellationRegistration = cancellation.Register(() =>
            {
                // Progress lines are emitted by ffmpeg, not by our clock. Registering directly with
                // the token keeps Cancel responsive even while an encoder is between progress writes.
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                    // The process can exit or be disposed at the same moment cancellation arrives.
                }
            });

            var stderrTask = Task.Run(() =>
            {
                string? line;
                while ((line = process.StandardError.ReadLine()) is not null)
                {
                    log?.WriteLine("# " + line);
                    lock (stderrTail)
                    {
                        stderrTail.Enqueue(line);
                        while (stderrTail.Count > 40)
                        {
                            stderrTail.Dequeue();
                        }
                    }
                }
            });

            string? progressLine;
            while ((progressLine = process.StandardOutput.ReadLine()) is not null)
            {
                if (cancellation.IsCancellationRequested)
                {
                    cancelled = true;
                    try
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    catch
                    {
                        // The process may have exited between the check and the kill.
                    }

                    break;
                }

                if (progressLine.StartsWith("out_time_us=", StringComparison.Ordinal)
                    && long.TryParse(progressLine.AsSpan("out_time_us=".Length), out var us)
                    && plan.DurationUs > 0)
                {
                    ProgressChanged?.Invoke(Math.Clamp(us / (double)plan.DurationUs, 0, 1));
                }

                LogLine?.Invoke(progressLine);
            }

            process.WaitForExit();
            stderrTask.Wait(TimeSpan.FromSeconds(5));
            exitCode = process.ExitCode;
        }
        catch (Exception ex)
        {
            sw.Stop();
            log?.Dispose();
            return new SequenceExportResult
            {
                Success = false,
                OutputPath = targetPath,
                SegmentCount = plan.Segments.Count,
                TotalFrames = plan.TotalFrames,
                ExpectedDurationSeconds = plan.DurationUs / 1_000_000.0,
                ElapsedMs = sw.Elapsed.TotalMilliseconds,
                FfmpegArguments = commandLine,
                Error = "ffmpeg could not be run: " + ex.Message,
                Warnings = warnings,
            };
        }

        sw.Stop();
        log?.Dispose();

        if (cancelled || cancellation.IsCancellationRequested)
        {
            return new SequenceExportResult
            {
                Success = false,
                OutputPath = targetPath,
                SegmentCount = plan.Segments.Count,
                TotalFrames = plan.TotalFrames,
                ExpectedDurationSeconds = plan.DurationUs / 1_000_000.0,
                ElapsedMs = sw.Elapsed.TotalMilliseconds,
                FfmpegArguments = commandLine,
                Error = "cancelled",
                Warnings = warnings,
            };
        }

        if (exitCode != 0)
        {
            string tail;
            lock (stderrTail)
            {
                tail = string.Join(Environment.NewLine, stderrTail);
            }

            return new SequenceExportResult
            {
                Success = false,
                ExitCode = exitCode,
                OutputPath = targetPath,
                SegmentCount = plan.Segments.Count,
                TotalFrames = plan.TotalFrames,
                ExpectedDurationSeconds = plan.DurationUs / 1_000_000.0,
                ElapsedMs = sw.Elapsed.TotalMilliseconds,
                FfmpegArguments = commandLine,
                Error = $"ffmpeg exited {exitCode}: {tail}",
                Warnings = warnings,
            };
        }

        return new SequenceExportResult
        {
            Success = true,
            ExitCode = exitCode,
            OutputPath = targetPath,
            SegmentCount = plan.Segments.Count,
            TotalFrames = plan.TotalFrames,
            ExpectedDurationSeconds = plan.DurationUs / 1_000_000.0,
            ElapsedMs = sw.Elapsed.TotalMilliseconds,
            FfmpegArguments = commandLine,
            Warnings = warnings,
        };
    }

    private static SequenceExportResult Cancelled(RenderPlan plan, string outputPath) => new()
    {
        Success = false,
        OutputPath = Path.GetFullPath(outputPath),
        SegmentCount = plan.Segments.Count,
        TotalFrames = plan.TotalFrames,
        ExpectedDurationSeconds = plan.DurationUs / 1_000_000.0,
        Error = "cancelled",
    };

    /// <summary>
    /// Reads the render back: duration within 1.5 frames of the plan, both streams present, and a full
    /// decode with no errors. This is the difference between "ffmpeg said 0" and "the file is a video".
    /// </summary>
    private static SequenceExportResult ValidateOutput(RenderPlan plan, string path, SequenceExportResult result)
    {
        if (!File.Exists(path))
        {
            return result with { Success = false, Error = "the render produced no file" };
        }

        MediaInfo info;
        try
        {
            info = MediaProbe.Inspect(path);
        }
        catch (Exception ex)
        {
            return result with { Success = false, Error = "the render could not be read back: " + ex.Message };
        }

        var expected = plan.DurationUs / 1_000_000.0;
        var tolerance = Math.Max(1.5 / Math.Max(plan.Fps, 1), 0.02);
        var problems = new List<string>();

        if (Math.Abs(info.Duration - expected) > tolerance)
        {
            problems.Add($"duration {info.Duration:0.000} s does not match the planned {expected:0.000} s");
        }

        if (info.Width != plan.Width || info.Height != plan.Height)
        {
            problems.Add($"resolution {info.Width}x{info.Height} does not match the canvas {plan.Width}x{plan.Height}");
        }

        if (string.IsNullOrEmpty(info.VideoCodec))
        {
            problems.Add("the output has no video stream");
        }

        if (string.IsNullOrEmpty(info.AudioCodec))
        {
            problems.Add("the output has no audio stream");
        }

        if (problems.Count > 0)
        {
            return result with
            {
                Success = false,
                Validated = false,
                ActualDurationSeconds = info.Duration,
                Width = info.Width,
                Height = info.Height,
                FrameRate = info.FrameRate,
                Error = "output validation failed: " + string.Join("; ", problems),
            };
        }

        var decode = MediaProbe.Run(FfmpegLocator.FfmpegPath,
            new[] { "-hide_banner", "-v", "error", "-i", path, "-f", "null", "-" });
        var decodeOk = decode.ExitCode == 0 && string.IsNullOrWhiteSpace(decode.StdErr);
        if (!decodeOk)
        {
            return result with
            {
                Success = false,
                Validated = true,
                DecodeChecked = true,
                ActualDurationSeconds = info.Duration,
                Width = info.Width,
                Height = info.Height,
                FrameRate = info.FrameRate,
                Error = "the output does not decode cleanly: " + decode.StdErr.Trim(),
            };
        }

        return result with
        {
            Validated = true,
            DecodeChecked = true,
            ActualDurationSeconds = info.Duration,
            Width = info.Width,
            Height = info.Height,
            FrameRate = info.FrameRate,
            VideoCodec = info.VideoCodec,
            AudioCodec = info.AudioCodec,
        };
    }

    internal static string BuildTempPath(string outputPath)
    {
        var directory = Path.GetDirectoryName(outputPath);
        var name = Path.GetFileNameWithoutExtension(outputPath);
        var extension = Path.GetExtension(outputPath);
        return Path.Combine(directory ?? ".", $".{name}.partial-{Guid.NewGuid().ToString("N")[..8]}{extension}");
    }

    private static void MoveIntoPlace(string temporaryPath, string destinationPath)
    {
        const int attempts = 5;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                // The non-overwrite overload maps to the normal same-directory rename path when
                // this is a new file.  In an application-container cache directory the overwrite
                // variant can be denied even though the newly rendered destination is absent.
                if (File.Exists(destinationPath))
                {
                    File.Move(temporaryPath, destinationPath, overwrite: true);
                }
                else
                {
                    File.Move(temporaryPath, destinationPath);
                }
                return;
            }
            catch (IOException) when (attempt < attempts)
            {
                Thread.Sleep(100);
            }
            catch (UnauthorizedAccessException) when (attempt < attempts)
            {
                Thread.Sleep(100);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // A leftover partial file in TEMP is not a reason to fail a render.
        }
    }

    /// <summary>The command line shown in reports: the real output path, quoted like the arguments.</summary>
    private static string BuildCommandLine(List<string> arguments, string displayPath)
    {
        var shown = arguments.ToList();
        shown[^1] = displayPath;
        return "\"" + FfmpegLocator.FfmpegPath + "\" " + string.Join(' ', shown.Select(RenderPlan.Quote));
    }
}
