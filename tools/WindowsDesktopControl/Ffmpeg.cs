using System.Diagnostics;
using System.Text;

namespace WindowsDesktopControl;

/// <summary>A physical-pixel rectangle used to crop captures and comparisons.</summary>
internal readonly record struct Rect(int Left, int Top, int Width, int Height);

/// <summary>
/// Screen capture and image comparison through FFmpeg.
///
/// Capture uses the <c>ddagrab</c> source (Windows Desktop Duplication API), which returns the
/// composited GPU desktop at the true physical resolution. GDI's BitBlt/CopyFromScreen is
/// deliberately not used: on this machine it returns stale frames intermittently, so a
/// "nothing changed" reading from it would be worthless as evidence.
///
/// Comparison also goes through FFmpeg: the two images are blended in difference mode and the raw
/// 8-bit luma of the result is read back on stdout, so the statistics come from actual decoded
/// pixels rather than from a library's idea of them.
/// </summary>
internal static class Ffmpeg
{
    internal static string Resolve(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            if (!File.Exists(explicitPath))
            {
                throw new FileNotFoundException($"ffmpeg not found at '{explicitPath}'");
            }

            return explicitPath;
        }

        var fromEnv = Environment.GetEnvironmentVariable("WDC_FFMPEG");
        if (!string.IsNullOrWhiteSpace(fromEnv) && File.Exists(fromEnv))
        {
            return fromEnv;
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim('"'), "ffmpeg.exe");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // Malformed PATH entry; keep looking.
            }
        }

        throw new FileNotFoundException("ffmpeg.exe was not found on PATH; pass --ffmpeg <path> or set WDC_FFMPEG");
    }

    internal static (int ExitCode, string StdOut, string StdErr) Run(string exe, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"could not start {exe}");

        var stdout = new MemoryStream();
        var copy = process.StandardOutput.BaseStream.CopyToAsync(stdout);
        var stderr = process.StandardError.ReadToEnd();
        copy.Wait();
        process.WaitForExit();
        return (process.ExitCode, Encoding.UTF8.GetString(stdout.ToArray()), stderr);
    }

    private static (int ExitCode, byte[] StdOut, string StdErr) RunBytes(string exe, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"could not start {exe}");
        var buffer = new MemoryStream();
        var copy = process.StandardOutput.BaseStream.CopyToAsync(buffer);
        var stderr = process.StandardError.ReadToEnd();
        copy.Wait();
        process.WaitForExit();
        return (process.ExitCode, buffer.ToArray(), stderr);
    }

    internal sealed record CaptureResult(string Path, int Width, int Height, int ExitCode, string Command, string StdErr);

    /// <summary>Grabs one frame of the physical desktop into <paramref name="output"/> as PNG.</summary>
    internal static CaptureResult Capture(string ffmpeg, string output, Rect? crop, bool drawMouse)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);

        var filters = new List<string> { "hwdownload", "format=bgra" };
        if (crop is { } c)
        {
            filters.Add($"crop={c.Width}:{c.Height}:{c.Left}:{c.Top}");
        }

        // First attempt passes the documented ddagrab options; the bare source is the fallback for
        // builds that name them differently. Which one worked is reported, never assumed.
        var attempts = new List<List<string>>
        {
            new()
            {
                "-hide_banner", "-loglevel", "error", "-f", "lavfi",
                "-i", $"ddagrab=output_idx=0:framerate=30:draw_mouse={(drawMouse ? 1 : 0)}",
                "-vf", string.Join(',', filters), "-frames:v", "1", "-y", output
            },
            new()
            {
                "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "ddagrab",
                "-vf", string.Join(',', filters), "-frames:v", "1", "-y", output
            }
        };

        var last = (exit: -1, err: string.Empty, cmd: string.Empty);
        foreach (var args in attempts)
        {
            var result = Run(ffmpeg, args);
            last = (result.ExitCode, result.StdErr, "ffmpeg " + string.Join(' ', args));
            if (result.ExitCode == 0 && File.Exists(output))
            {
                var (w, h) = PngSize(output);
                return new CaptureResult(output, w, h, result.ExitCode, last.cmd, result.StdErr);
            }
        }

        return new CaptureResult(output, 0, 0, last.exit, last.cmd, last.err);
    }

    /// <summary>Reads the IHDR block directly; no image library is needed to check a capture's size.</summary>
    internal static (int Width, int Height) PngSize(string path)
    {
        using var stream = File.OpenRead(path);
        var header = new byte[24];
        var read = stream.Read(header, 0, header.Length);
        if (read < 24 || header[0] != 0x89 || header[1] != 'P' || header[2] != 'N' || header[3] != 'G')
        {
            return (0, 0);
        }

        static int Big(byte[] b, int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];
        return (Big(header, 16), Big(header, 20));
    }

    internal sealed record DiffResult(double MeanDelta, double ChangedPercent, long Samples, int Width, int Height, int ExitCode, string StdErr);

    /// <summary>
    /// Compares two images of the same size. Mean delta is the average absolute luma difference
    /// (0-255); changed percent counts sampled pixels whose difference exceeds the threshold.
    /// </summary>
    internal static DiffResult Diff(string ffmpeg, string imageA, string imageB, Rect? crop, int threshold, int step)
    {
        var chain = new StringBuilder();
        var cropFilter = crop is { } c ? $",crop={c.Width}:{c.Height}:{c.Left}:{c.Top}" : string.Empty;
        chain.Append("[0:v]format=gray").Append(cropFilter).Append("[a];");
        chain.Append("[1:v]format=gray").Append(cropFilter).Append("[b];");
        chain.Append("[a][b]blend=all_mode=difference");

        var args = new[]
        {
            "-hide_banner", "-loglevel", "error",
            "-i", imageA, "-i", imageB,
            "-lavfi", chain.ToString(),
            "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "gray", "-"
        };

        var (exit, bytes, err) = RunBytes(ffmpeg, args);
        if (exit != 0 || bytes.Length == 0)
        {
            return new DiffResult(0, 0, 0, 0, 0, exit, err);
        }

        // Dimensions come from the raw stream length together with the (possibly cropped) size.
        var (w, h) = crop is { } cc ? (cc.Width, cc.Height) : PngSize(imageA);
        if (w <= 0 || h <= 0 || bytes.Length < w * h)
        {
            return new DiffResult(0, 0, 0, w, h, exit, err);
        }

        long sum = 0;
        long samples = 0;
        long changed = 0;
        var stride = Math.Max(1, step);
        for (var y = 0; y < h; y += stride)
        {
            var row = y * w;
            for (var x = 0; x < w; x += stride)
            {
                var v = bytes[row + x];
                sum += v;
                samples++;
                if (v > threshold)
                {
                    changed++;
                }
            }
        }

        var mean = samples == 0 ? 0 : (double)sum / samples;
        var percent = samples == 0 ? 0 : 100.0 * changed / samples;
        return new DiffResult(Math.Round(mean, 3), Math.Round(percent, 3), samples, w, h, exit, err);
    }
}
