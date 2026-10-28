using System.Diagnostics;
using System.Globalization;
using System.Text;
using ReaVideoTrim.Timeline;

namespace ReaVideoTrim.Rendering;

public sealed record SequenceAudioResult
{
    public bool Success { get; init; }

    public string Path { get; init; } = string.Empty;

    public double DurationSeconds { get; init; }

    public int SampleRate { get; init; }

    public int Channels { get; init; }

    /// <summary>Frames of audio in the file (one frame = one sample per channel).</summary>
    public long SampleFrames { get; init; }

    /// <summary>True when no lane was audible: the file is silence, and playback can skip it.</summary>
    public bool Silent { get; init; }

    public double ElapsedMs { get; init; }

    public string Error { get; init; } = string.Empty;

    public string ToJson() => System.Text.Json.JsonSerializer.Serialize(new
    {
        success = Success,
        path = Path,
        duration_s = Math.Round(DurationSeconds, 6),
        sample_rate = SampleRate,
        channels = Channels,
        sample_frames = SampleFrames,
        silent = Silent,
        elapsed_ms = Math.Round(ElapsedMs, 1),
        error = Error,
    }, JsonOpts.Instance);
}

/// <summary>
/// Renders the sequence's audio for preview playback.
///
/// It is the *same* graph the export uses: <see cref="RenderPlanBuilder.BuildAudio"/> runs the one
/// segment/lane mixer, so muted tracks are excluded, hidden tracks do not matter, gaps are real
/// silence, each clip is read from its own source offset, and clips carrying audio contribute through
/// exactly the same atrim/aresample/amix/limiter chain as an export. The output is PCM WAV because
/// playback needs random access: seeking to a timeline position becomes a byte offset instead of a
/// new render.
/// </summary>
public static class SequenceAudio
{
    public const int SampleRate = RenderPlanBuilder.DefaultAudioSampleRate;

    public const int Channels = 2;

    /// <summary>Audio longer than this is refused rather than held in memory.</summary>
    public const double MaxDurationSeconds = 3600;

    /// <summary>Renders the whole sequence's audio to a WAV file. Never leaves a partial file behind.</summary>
    public static SequenceAudioResult Render(ProjectFile project, string outputPath, CancellationToken cancellation)
    {
        FfmpegLocator.Resolve();
        var clock = Stopwatch.StartNew();
        var full = Path.GetFullPath(outputPath);
        var temp = full + ".partial-" + Guid.NewGuid().ToString("N")[..8];

        RenderPlan plan;
        try
        {
            plan = RenderPlanBuilder.BuildAudio(project, new ExportRequest());
        }
        catch (RenderPlanException ex)
        {
            return new SequenceAudioResult { Success = false, Error = $"{ex.Code}: {ex.Message}" };
        }

        if (plan.DurationUs / 1_000_000.0 > MaxDurationSeconds)
        {
            return new SequenceAudioResult
            {
                Success = false,
                Error = $"audio_too_long: this timeline is {plan.DurationUs / 1_000_000.0:0} s; preview audio renders at most {MaxDurationSeconds:0} s",
            };
        }

        var arguments = plan.Arguments.ToList();
        arguments[^1] = temp;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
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

            using var process = Process.Start(psi);
            if (process is null)
            {
                return new SequenceAudioResult { Success = false, Error = "ffmpeg could not be started" };
            }

            var stderr = new StringBuilder();
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                {
                    stderr.AppendLine(e.Data);
                }
            };
            process.BeginErrorReadLine();
            process.StandardOutput.ReadToEnd();

            using var registration = cancellation.Register(() =>
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                    // Already gone.
                }
            });

            process.WaitForExit();

            if (cancellation.IsCancellationRequested)
            {
                TryDelete(temp);
                return new SequenceAudioResult { Success = false, Error = "cancelled" };
            }

            if (process.ExitCode != 0 || !File.Exists(temp))
            {
                TryDelete(temp);
                return new SequenceAudioResult
                {
                    Success = false,
                    Error = $"ffmpeg exited {process.ExitCode}: {Tail(stderr.ToString())}",
                };
            }

            var wave = ReadWaveInfo(temp);
            File.Move(temp, full, overwrite: true);

            return new SequenceAudioResult
            {
                Success = true,
                Path = full,
                DurationSeconds = wave.DurationSeconds,
                SampleRate = wave.SampleRate,
                Channels = wave.Channels,
                SampleFrames = wave.SampleFrames,
                Silent = plan.Segments.All(s => s.AudioLanes.Count == 0),
                ElapsedMs = clock.Elapsed.TotalMilliseconds,
            };
        }
        catch (Exception ex)
        {
            TryDelete(temp);
            return new SequenceAudioResult { Success = false, Error = ex.Message };
        }
    }

    /// <summary>
    /// Reads a PCM WAV into memory as interleaved 16-bit samples. The headers are parsed rather than
    /// assumed: ffmpeg writes a canonical 44-byte header for this format, but a stray extra chunk would
    /// otherwise be played as a burst of noise.
    /// </summary>
    public static (short[] Samples, int SampleRate, int Channels, long SampleFrames) ReadSamples(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 44
            || Encoding.ASCII.GetString(bytes, 0, 4) != "RIFF"
            || Encoding.ASCII.GetString(bytes, 8, 4) != "WAVE")
        {
            throw new InvalidDataException("the rendered preview audio is not a WAV file");
        }

        var offset = 12;
        int sampleRate = SampleRate, channels = Channels, bits = 16;
        var dataOffset = -1;
        var dataLength = 0;

        while (offset + 8 <= bytes.Length)
        {
            var id = Encoding.ASCII.GetString(bytes, offset, 4);
            var size = BitConverter.ToInt32(bytes, offset + 4);
            var body = offset + 8;
            if (id == "fmt " && size >= 16)
            {
                channels = BitConverter.ToInt16(bytes, body + 2);
                sampleRate = BitConverter.ToInt32(bytes, body + 4);
                bits = BitConverter.ToInt16(bytes, body + 14);
            }
            else if (id == "data")
            {
                dataOffset = body;
                dataLength = Math.Min(size, bytes.Length - body);
            }

            offset = body + size + (size % 2);
        }

        if (dataOffset < 0 || dataLength <= 0)
        {
            throw new InvalidDataException("the rendered preview audio has no samples");
        }

        if (bits != 16)
        {
            throw new InvalidDataException($"the rendered preview audio is {bits}-bit; 16-bit PCM was expected");
        }

        var samples = new short[dataLength / 2];
        Buffer.BlockCopy(bytes, dataOffset, samples, 0, samples.Length * 2);
        var frames = channels > 0 ? samples.Length / channels : 0;
        return (samples, sampleRate, channels, frames);
    }

    private static (double DurationSeconds, int SampleRate, int Channels, long SampleFrames) ReadWaveInfo(string path)
    {
        var (samples, rate, channels, frames) = ReadSamples(path);
        return (rate > 0 ? frames / (double)rate : 0, rate, channels, frames);
    }

    private static string Tail(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return lines.Length == 0 ? string.Empty : lines[^1].Trim();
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
            // Best effort: a leftover partial file is regenerated next time.
        }
    }

    /// <summary>Sample index that plays at a timeline position, for seeking the player.</summary>
    public static long SampleFrameAt(long atUs, int sampleRate) =>
        Math.Max(0, (long)((Int128)atUs * sampleRate / 1_000_000));

    /// <summary>Timeline position a sample index corresponds to.</summary>
    public static long MicrosecondsAt(long sampleFrame, int sampleRate) =>
        sampleRate <= 0 ? 0 : (long)((Int128)sampleFrame * 1_000_000 / sampleRate);
}
