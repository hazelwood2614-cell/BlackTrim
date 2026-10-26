using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace ReaVideoTrim;

/// <summary>
/// Reads source properties with ffprobe. This is the "import" step of the workflow: the file is
/// inspected, never modified.
/// </summary>
public static class MediaProbe
{
    public static MediaInfo Inspect(string path)
    {
        FfmpegLocator.Resolve();
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("Source file not found: " + path, path);
        }

        var psi = new ProcessStartInfo(FfmpegLocator.FfprobePath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-print_format");
        psi.ArgumentList.Add("json");
        psi.ArgumentList.Add("-show_format");
        psi.ArgumentList.Add("-show_streams");
        psi.ArgumentList.Add(path);

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start ffprobe.");
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit(60000);

        if (p.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"ffprobe could not read the file (exit {p.ExitCode}): {stderr.Trim()}");
        }

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;

        double duration = 0;
        if (root.TryGetProperty("format", out var fmt))
        {
            duration = GetDouble(fmt, "duration");
        }

        int width = 0, height = 0, audioRate = 0, audioChannels = 0;
        double frameRate = 0;
        long frameCount = 0;
        string videoCodec = string.Empty, audioCodec = string.Empty, pixelFormat = string.Empty;
        double videoStreamDuration = 0;

        if (root.TryGetProperty("streams", out var streams))
        {
            foreach (var s in streams.EnumerateArray())
            {
                var type = GetString(s, "codec_type");
                if (type == "video")
                {
                    videoCodec = GetString(s, "codec_name");
                    pixelFormat = GetString(s, "pix_fmt");
                    width = (int)GetDouble(s, "width");
                    height = (int)GetDouble(s, "height");
                    frameRate = ParseRatio(GetString(s, "r_frame_rate"));
                    if (frameRate <= 0)
                    {
                        frameRate = ParseRatio(GetString(s, "avg_frame_rate"));
                    }

                    frameCount = (long)GetDouble(s, "nb_frames");
                    videoStreamDuration = GetDouble(s, "duration");
                }
                else if (type == "audio")
                {
                    audioCodec = GetString(s, "codec_name");
                    audioRate = (int)GetDouble(s, "sample_rate");
                    audioChannels = (int)GetDouble(s, "channels");
                }
            }
        }

        if (videoStreamDuration > 0)
        {
            // The stream duration is the safer number when the container duration is absent.
            duration = duration > 0 ? Math.Min(duration, videoStreamDuration) : videoStreamDuration;
        }

        if (duration <= 0)
        {
            throw new InvalidOperationException("The file has no readable duration.");
        }

        return new MediaInfo
        {
            Path = Path.GetFullPath(path),
            FileSize = new FileInfo(path).Length,
            Duration = duration,
            Width = width,
            Height = height,
            FrameRate = frameRate,
            VideoCodec = videoCodec,
            PixelFormat = pixelFormat,
            VideoFrameCount = frameCount,
            AudioCodec = audioCodec,
            AudioSampleRate = audioRate,
            AudioChannels = audioChannels,
        };
    }

    /// <summary>Frame rate expressed as a calculated average, from decoded frame timestamps.</summary>
    public static double MeasureFrameRate(string path)
    {
        var (exit, stdout, _) = Run(FfmpegLocator.FfprobePath, new[]
        {
            "-hide_banner", "-v", "error", "-select_streams", "v:0",
            "-count_frames", "-show_entries", "stream=nb_read_frames", "-of", "csv=p=0", path,
        });
        if (exit == 0 && long.TryParse(stdout.Trim(), out var frames) && frames > 0)
        {
            var info = Inspect(path);
            if (info.Duration > 0)
            {
                return frames / info.Duration;
            }
        }

        return 0;
    }

    internal static (int ExitCode, string StdOut, string StdErr) Run(string exe, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(exe)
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

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start " + exe);
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit(120000);
        return (p.ExitCode, stdout, stderr);
    }

    private static string GetString(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    private static double GetDouble(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v))
        {
            return 0;
        }

        if (v.ValueKind == JsonValueKind.Number)
        {
            return v.GetDouble();
        }

        return v.ValueKind == JsonValueKind.String
            && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                ? d
                : 0;
    }

    private static double ParseRatio(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return 0;
        }

        var parts = value.Split('/');
        if (parts.Length == 2
            && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
            && d > 0)
        {
            return n / d;
        }

        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var single) ? single : 0;
    }
}
