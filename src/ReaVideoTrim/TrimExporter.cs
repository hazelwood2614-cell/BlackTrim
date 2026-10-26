using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace ReaVideoTrim;

/// <summary>
/// The export engine. It re-encodes the selected range instead of copying streams, because a
/// stream copy can only cut at keyframes: our 20 s test clip has a 2 s GOP, so a copy at 5 s or
/// 12 s would silently move the cut to 4 s or 12 s. Frame-accurate boundaries are a requirement
/// of this prototype, so decoding and re-encoding is the default and only path here.
/// </summary>
public sealed class TrimExporter
{
    private readonly List<string> _stderrTail = new();

    /// <summary>Progress in the range 0..1, relative to the requested range.</summary>
    public event Action<double>? ProgressChanged;

    /// <summary>Raw ffmpeg progress key/values, for logging and diagnostics.</summary>
    public event Action<string>? LogLine;

    public ExportResult Export(
        MediaInfo source,
        TrimRange range,
        string outputPath,
        ExportSettings settings,
        string? logPath,
        CancellationToken cancellation)
    {
        FfmpegLocator.Resolve();

        var requested = range.DurationSeconds;

        // Write to a sibling temporary file and move it into place only after the output has been
        // verified. A failed or cancelled export can therefore never truncate, delete or corrupt a
        // file that already exists at the destination - the previous behaviour deleted the
        // destination path on failure, which could destroy a user's earlier export.
        var tempPath = BuildTempPath(outputPath);
        var args = BuildArguments(source, range, tempPath, settings);
        var commandLine = "\"" + FfmpegLocator.FfmpegPath + "\" " + string.Join(' ', args.Select(Quote));

        var psi = new ProcessStartInfo(FfmpegLocator.FfmpegPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        StreamWriter? log = null;
        var logWarning = string.Empty;
        if (!string.IsNullOrWhiteSpace(logPath))
        {
            // Diagnostics must never be able to fail an export: if the log location is not
            // writable, the export still runs and the result says the log was skipped.
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(logPath))!);
                log = new StreamWriter(logPath, append: false, Encoding.UTF8) { AutoFlush = true };
            }
            catch (Exception ex)
            {
                log = null;
                logWarning = "The ffmpeg log could not be written to " + logPath + ": " + ex.Message;
            }
        }

        if (log is not null)
        {
            log.WriteLine("# ffprobe source : " + MediaProbe.Run(FfmpegLocator.FfprobePath,
                new[] { "-hide_banner", "-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", source.Path }).StdOut.Trim());
            log.WriteLine("# source         : " + source.Path);
            log.WriteLine("# range          : " + range.StartSeconds.ToString("F6", CultureInfo.InvariantCulture)
                + " -> " + range.EndSeconds.ToString("F6", CultureInfo.InvariantCulture)
                + "  (" + requested.ToString("F6", CultureInfo.InvariantCulture) + " s)");
            log.WriteLine("# command        : " + commandLine);
            log.WriteLine("# ------------------------------------------------");
        }

        var sw = Stopwatch.StartNew();
        var output = string.Empty;
        var exitCode = -1;
        var cancelled = false;
        var started = false;

        try
        {
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start ffmpeg.");
            started = true;

            var stderrTask = Task.Run(() => PumpStderr(p, log));

            string? line;
            while ((line = p.StandardOutput.ReadLine()) is not null)
            {
                if (cancelled)
                {
                    break;
                }

                LogLine?.Invoke(line);
                log?.WriteLine(line);

                if (line.StartsWith("out_time_us=", StringComparison.Ordinal)
                    && long.TryParse(line.AsSpan("out_time_us=".Length), out var us)
                    && requested > 0.000001)
                {
                    var fraction = Math.Clamp(us / 1_000_000.0 / requested, 0, 1);
                    ProgressChanged?.Invoke(fraction);
                }
                else if (line.StartsWith("progress=", StringComparison.Ordinal))
                {
                    var state = line["progress=".Length..].Trim();
                    if (state == "end")
                    {
                        ProgressChanged?.Invoke(1);
                    }
                }
            }

            if (cancellation.IsCancellationRequested)
            {
                cancelled = true;
                Kill(p);
            }

            p.WaitForExit(120000);

            if (cancelled)
            {
                exitCode = -2;
            }
            else
            {
                exitCode = p.ExitCode;
            }

            stderrTask.Wait(5000);
        }
        catch (Exception ex)
        {
            output = ex.Message;
            if (!started)
            {
                exitCode = -1;
            }
        }
        finally
        {
            sw.Stop();
            if (log is not null)
            {
                log.WriteLine("# ------------------------------------------------");
                log.WriteLine("# ffmpeg exit    : " + exitCode);
                log.WriteLine("# elapsed        : " + sw.ElapsedMilliseconds + " ms");
                log.WriteLine("# output         : " + outputPath);
                log.WriteLine("# temp file      : " + tempPath);
                log.Dispose();
            }
        }

        var verified = TryVerify(tempPath, out var actual, out var verifyError);
        var success = exitCode == 0 && verified;
        var warnings = new List<string>();
        if (logWarning.Length > 0)
        {
            warnings.Add(logWarning);
        }

        if (!success)
        {
            if (cancelled)
            {
                output = "Export cancelled by the user.";
            }
            else if (exitCode != 0)
            {
                // Prefer the actual complaints over the stream dump ffmpeg prints before failing.
                string[] lines;
                lock (_stderrTail)
                {
                    lines = _stderrTail.ToArray();
                }

                var relevant = lines.Where(l =>
                        l.Contains("error", StringComparison.OrdinalIgnoreCase)
                        || l.Contains("invalid", StringComparison.OrdinalIgnoreCase)
                        || l.Contains("failed", StringComparison.OrdinalIgnoreCase)
                        || l.Contains("no such file", StringComparison.OrdinalIgnoreCase))
                    .Select(l => l.Trim())
                    .Where(l => l.Length > 0)
                    .ToArray();

                if (relevant.Length == 0)
                {
                    relevant = lines.TakeLast(3).Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
                }

                output = $"ffmpeg exited with code {exitCode}. " + string.Join(" | ", relevant);
            }
            else if (verifyError.Length > 0)
            {
                output = "Output verification failed: " + verifyError;
            }

            // Only the temporary file is removed; the destination is left exactly as it was.
            TryDelete(tempPath);
        }
        else
        {
            try
            {
                File.Move(tempPath, outputPath, overwrite: true);
            }
            catch (Exception ex)
            {
                success = false;
                output = "The export succeeded but the destination could not be replaced: " + ex.Message;
                TryDelete(tempPath);
            }
        }

        if (success)
        {
            var delta = Math.Abs(actual.Duration - requested);
            if (delta > 0.5)
            {
                warnings.Add($"Output duration {actual.Duration:0.000} s differs from the requested {requested:0.000} s by {delta:0.000} s.");
            }

            if (source.Width != 0 && (actual.Width != source.Width || actual.Height != source.Height))
            {
                warnings.Add($"Output is {actual.Width}x{actual.Height}, source is {source.Width}x{source.Height}.");
            }

            if (source.HasAudio && string.IsNullOrEmpty(actual.AudioCodec))
            {
                warnings.Add("Source has audio but the output has no audio stream.");
            }
        }

        return new ExportResult
        {
            Success = success,
            ExitCode = exitCode,
            SourcePath = source.Path,
            OutputPath = outputPath,
            StartSeconds = range.StartSeconds,
            EndSeconds = range.EndSeconds,
            RequestedDuration = requested,
            ActualDuration = actual.Duration,
            ActualWidth = actual.Width,
            ActualHeight = actual.Height,
            ActualFrameRate = actual.FrameRate,
            VideoCodec = actual.VideoCodec,
            AudioCodec = actual.AudioCodec,
            OutputBytes = success && File.Exists(outputPath) ? new FileInfo(outputPath).Length : 0,
            ElapsedMs = sw.ElapsedMilliseconds,
            FfmpegArguments = commandLine,
            Error = success ? string.Empty : output,
            Warnings = warnings,
        };
    }

    /// <summary>
    /// A temporary sibling of the destination: same directory (so the final move is a rename on
    /// one volume) and the same extension (so ffmpeg still selects the intended muxer).
    /// </summary>
    private static string BuildTempPath(string outputPath)
    {
        var full = Path.GetFullPath(outputPath);
        var directory = Path.GetDirectoryName(full) ?? ".";
        var name = Path.GetFileNameWithoutExtension(full);
        var extension = Path.GetExtension(full);
        if (string.IsNullOrEmpty(extension))
        {
            extension = ".mp4";
        }

        return Path.Combine(directory, "." + name + ".partial-" + Guid.NewGuid().ToString("N")[..8] + extension);
    }

    private List<string> BuildArguments(MediaInfo source, TrimRange range, string outputPath, ExportSettings settings)
    {
        var ci = CultureInfo.InvariantCulture;
        var args = new List<string>
        {
            "-hide_banner",
            "-nostdin",
            "-y",
            "-ss", range.StartSeconds.ToString("F6", ci),   // input seek, then decode to the exact point
            "-i", source.Path,
            "-t", range.DurationSeconds.ToString("F6", ci),
            "-map", "0:v:0",
        };

        if (source.HasAudio)
        {
            args.Add("-map");
            args.Add("0:a:0");
        }

        args.AddRange(new[]
        {
            "-c:v", "libx264",
            "-preset", settings.Preset,
            "-crf", settings.Crf.ToString(ci),
            "-pix_fmt", "yuv420p",
        });

        if (settings.Width is { } w && settings.Height is { } h)
        {
            args.Add("-vf");
            args.Add($"scale={w}:{h}");
        }

        if (settings.FrameRate is { } fps and > 0)
        {
            args.Add("-r");
            args.Add(fps.ToString("0.###", ci));
        }

        if (source.HasAudio)
        {
            args.AddRange(new[] { "-c:a", "aac", "-b:a", settings.AudioBitrateKbps + "k" });
        }
        else
        {
            args.Add("-an");
        }

        args.AddRange(new[]
        {
            "-movflags", "+faststart",
            "-progress", "pipe:1",
            "-nostats",
            outputPath,
        });

        return args;
    }

    private void PumpStderr(Process p, StreamWriter? log)
    {
        try
        {
            string? line;
            while ((line = p.StandardError.ReadLine()) is not null)
            {
                log?.WriteLine(line);
                lock (_stderrTail)
                {
                    _stderrTail.Add(line);
                    if (_stderrTail.Count > 200)
                    {
                        _stderrTail.RemoveAt(0);
                    }

                    if (line.Contains("error", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("deprecated", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("invalid", StringComparison.OrdinalIgnoreCase))
                    {
                        LogLine?.Invoke("[stderr] " + line);
                    }
                }
            }
        }
        catch
        {
            // The pipe closes when the process is killed; nothing useful to report.
        }
    }

    private static void Kill(Process p)
    {
        try
        {
            if (!p.HasExited)
            {
                p.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Already gone.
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
            // Leaving a partial file behind is reported through the missing-output path instead.
        }
    }

    private static bool TryVerify(string path, out MediaInfo actual, out string error)
    {
        actual = new MediaInfo();
        if (!File.Exists(path) || new FileInfo(path).Length == 0)
        {
            error = "ffmpeg reported success but produced no output file.";
            return false;
        }

        try
        {
            actual = MediaProbe.Inspect(path);
        }
        catch (Exception ex)
        {
            error = "The output cannot be read back: " + ex.Message;
            return false;
        }

        if (actual.Duration <= 0)
        {
            error = "The output has no readable duration.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static string Quote(string value) =>
        value.Any(char.IsWhiteSpace) || value.Contains('"') ? "\"" + value.Replace("\"", "\\\"") + "\"" : value;
}
