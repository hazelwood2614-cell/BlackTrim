using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using ReaVideoTrim.Rendering;

namespace ReaVideoTrim;

/// <summary>
/// The preview. Frames come from ffmpeg as raw BGRA, so the same decoder path serves both the
/// still-frame seek used when scrubbing and the continuous read used when playing. Playback uses
/// ffmpeg's own pacing (-re), which keeps the preview honest and avoids a hand-rolled frame clock.
/// </summary>
public sealed class FrameSource : IDisposable
{
    private Process? _process;
    private Task<string>? _diagnostics;
    private readonly int _frameBytes;
    private readonly byte[] _buffer;
    private readonly object _gate = new();

    private FrameSource(int width, int height)
    {
        Width = width;
        Height = height;
        _frameBytes = width * height * 4;
        _buffer = new byte[_frameBytes];
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>Decodes exactly one frame at the given source time and returns it.</summary>
    public static Bitmap? GrabFrame(MediaInfo info, double atSeconds, int thumbnailWidth = 0)
    {
        var outWidth = info.Width;
        var outHeight = info.Height;
        string? videoFilter = null;
        if (thumbnailWidth > 0 && thumbnailWidth < info.Width && info.Width > 0)
        {
            outHeight = (int)Math.Round(info.Height * (thumbnailWidth / (double)info.Width) / 2.0) * 2;
            outWidth = thumbnailWidth;
            videoFilter = $"scale={outWidth}:{outHeight}";
        }

        return GrabFrame(info, atSeconds, outWidth, outHeight, videoFilter);
    }

    /// <summary>
    /// Decodes one frame scaled to exactly <paramref name="width"/> x <paramref name="height"/>. This is
    /// the compositing path: the caller already decided the size with the shared layout, so the decode
    /// must not re-derive one and land half a pixel away from the render.
    /// </summary>
    public static Bitmap? GrabFrame(MediaInfo info, double atSeconds, int width, int height) =>
        GrabFrame(info, atSeconds, width, height, null);

    /// <summary>
    /// The same decode, reporting where the time went into <paramref name="stages"/> when the caller
    /// asked for a profile. The timings are taken around the real calls, so a profiled run does the
    /// same work as an unprofiled one.
    /// </summary>
    public static Bitmap? GrabFrame(MediaInfo info, double atSeconds, int width, int height, FrameStages? stages)
    {
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        return GrabFrame(info, atSeconds, width, height, $"scale={width}:{height}:flags=bicubic", stages);
    }

    /// <summary>
    /// A decode that may ask the decoder to use a hardware accel method. The method is only ever a
    /// request: ffmpeg falls back on its own when the device is missing, and the caller checks the frame
    /// it receives, so an accel path that is unavailable never changes what is shown.
    /// </summary>
    public static Bitmap? GrabFrame(MediaInfo info, double atSeconds, int width, int height, FrameStages? stages,
        string? hwaccel)
    {
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        return GrabFrame(info, atSeconds, width, height, $"scale={width}:{height}:flags=bicubic", stages, hwaccel);
    }

    private static Bitmap? GrabFrame(MediaInfo info, double atSeconds, int outWidth, int outHeight, string? videoFilter,
        FrameStages? stages = null, string? hwaccel = null)
    {
        FfmpegLocator.Resolve();
        var ci = CultureInfo.InvariantCulture;

        // `-ss` selects the first frame whose timestamp is at or after the requested time, which for a
        // timestamp inside a frame returns the *next* frame. Seeking half a source frame earlier makes
        // the selection land on the frame that contains the requested time - the frame a viewer sees at
        // that instant, and the one the export's frame counting shows.
        var halfFrame = info.FrameDuration > 0 ? info.FrameDuration * 0.5 : 0;
        var time = Math.Clamp(atSeconds - halfFrame, 0, Math.Max(0, info.Duration - 0.001));

        var psi = new ProcessStartInfo(FfmpegLocator.FfmpegPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        var args = new List<string>
        {
            "-hide_banner", "-nostdin", "-loglevel", "error",
        };

        if (!string.IsNullOrEmpty(hwaccel))
        {
            args.AddRange(new[] { "-hwaccel", hwaccel });
        }

        args.AddRange(new[] { "-ss", time.ToString("F6", ci), "-i", info.Path, "-frames:v", "1", "-an" });

        if (!string.IsNullOrEmpty(videoFilter))
        {
            args.AddRange(new[] { "-vf", videoFilter });
        }

        args.AddRange(new[] { "-f", "rawvideo", "-pix_fmt", "bgra", "-" });

        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        try
        {
            var started = FrameStages.Now();
            using var p = Process.Start(psi);
            if (p is null)
            {
                return null;
            }

            var spawned = FrameStages.Now();
            if (stages is not null)
            {
                stages.SpawnMs = FrameStages.MsSince(started);
            }

            var expected = outWidth * outHeight * 4;
            var bytes = new byte[expected];

            // stderr is drained from the moment the process starts, on its own task. Reading it only
            // after stdout had finished deadlocked the caller whenever ffmpeg wrote more than a pipe
            // buffer of diagnostics - a failing hardware-accel attempt does exactly that - because the
            // child then blocked on stderr and never closed stdout.
            var diagnostics = p.StandardError.ReadToEndAsync();

            // The first chunk is timed separately from the rest: it is the one that waits for ffmpeg to
            // start, seek and produce the frame, while the remainder is only the pipe carrying pixels.
            var (read, firstAt) = ReadExactly(p.StandardOutput.BaseStream, bytes, expected, spawned, p);
            p.WaitForExit(15000);
            try
            {
                diagnostics.Wait(2000);
            }
            catch
            {
                // Diagnostics are for the error message only.
            }

            if (read < expected)
            {
                return null;
            }

            if (stages is not null)
            {
                stages.FirstFrameMs = (firstAt - spawned) * 1000.0 / Stopwatch.Frequency;
                stages.PipeMs = (FrameStages.Now() - firstAt) * 1000.0 / Stopwatch.Frequency;
            }

            var converted = FrameStages.Now();
            var bitmap = ToBitmap(bytes, outWidth, outHeight);
            if (stages is not null)
            {
                stages.ConvertMs = FrameStages.MsSince(converted);
            }

            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Starts a paced decode from <paramref name="fromSeconds"/>. Read frames with
    /// <see cref="TryReadFrame"/> until it returns null.
    /// </summary>
    public static FrameSource Start(MediaInfo info, double fromSeconds)
    {
        FfmpegLocator.Resolve();
        var ci = CultureInfo.InvariantCulture;
        var source = new FrameSource(info.Width, info.Height);

        var psi = new ProcessStartInfo(FfmpegLocator.FfmpegPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var a in new[]
        {
            "-hide_banner", "-nostdin", "-loglevel", "error",
            "-re",                                       // pace output at the source frame rate
            "-ss", Math.Clamp(fromSeconds, 0, Math.Max(0, info.Duration - 0.001)).ToString("F6", ci),
            "-i", info.Path,
            "-an",
            "-f", "rawvideo",
            "-pix_fmt", "bgra",
            "-",
        })
        {
            psi.ArgumentList.Add(a);
        }

        source._process = Process.Start(psi);
        if (source._process is null)
        {
            throw new InvalidOperationException("Could not start the preview decoder.");
        }

        // Drained while it plays, not at the end: a decoder that writes more than a pipe buffer of
        // diagnostics would otherwise block on stderr and stall the frames this reads from stdout.
        source._diagnostics = source._process.StandardError.ReadToEndAsync();
        return source;
    }

    /// <summary>Reads the next decoded frame, or null when the stream ends or playback is stopped.</summary>
    public Bitmap? TryReadFrame()
    {
        lock (_gate)
        {
            var p = _process;
            if (p is null || p.HasExited)
            {
                return null;
            }

            var read = ReadExactly(p.StandardOutput.BaseStream, _buffer, _frameBytes, 0, p).Read;
            if (read < _frameBytes)
            {
                return null;
            }

            return ToBitmap(_buffer, Width, Height);
        }
    }

    public void Stop()
    {
        Process? p;
        lock (_gate)
        {
            p = _process;
            _process = null;
        }

        if (p is null)
        {
            return;
        }

        try
        {
            if (!p.HasExited)
            {
                p.Kill(entireProcessTree: true);
            }

            _diagnostics?.Wait(1000);
        }
        catch
        {
            // Already gone.
        }
    }

    public void Dispose() => Stop();

    private static int ReadExactly(Stream stream, byte[] buffer, int count) => ReadExactly(stream, buffer, count, 0, null).Read;

    /// <summary>How long a single frame read may take before the decoder is treated as hung.</summary>
    private const int FrameReadTimeoutMs = 15000;

    /// <summary>
    /// Fills the buffer, also reporting the timestamp of the first byte that arrived. That timestamp is
    /// what separates "ffmpeg took this long to produce the frame" from "the pipe took this long to
    /// deliver it" - two costs with different fixes.
    ///
    /// The read is bounded and the decoder killed when it overruns: a pipe read has no timeout of its
    /// own, so one wedged ffmpeg (a hardware-accel attempt waiting on a device that is not there) used
    /// to block the caller forever with no frame and no error.
    /// </summary>
    private static (int Read, long FirstByteAt) ReadExactly(Stream stream, byte[] buffer, int count, long startTimestamp,
        Process? owner)
    {
        var offset = 0;
        var firstAt = startTimestamp;
        var deadline = Environment.TickCount64 + FrameReadTimeoutMs;
        while (offset < count)
        {
            int n;
            try
            {
                var pending = stream.ReadAsync(buffer, offset, count - offset);
                var remaining = (int)Math.Max(1, deadline - Environment.TickCount64);
                if (!pending.Wait(remaining))
                {
                    TryKill(owner);
                    break;
                }

                n = pending.Result;
            }
            catch (IOException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (AggregateException)
            {
                break;
            }

            if (n <= 0)
            {
                break;
            }

            if (offset == 0)
            {
                firstAt = FrameStages.Now();
            }

            offset += n;
        }

        return (offset, firstAt);
    }

    private static void TryKill(Process? process)
    {
        try
        {
            if (process is { HasExited: false })
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // It exited between the check and the kill.
        }
    }

    /// <summary>
    /// A bitmap over a raw BGRA frame. Public because the playback decoder reads its frames from one
    /// long-lived process and shares this conversion rather than keeping a second copy of it beside it.
    /// </summary>
    public static Bitmap FromBgra(byte[] bgra, int width, int height) => ToBitmap(bgra, width, height);

    private static Bitmap ToBitmap(byte[] bgra, int width, int height)
    {
        var bmp = new Bitmap(width, height, PixelFormat.Format32bppRgb);
        var data = bmp.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            var stride = data.Stride;
            var rowBytes = width * 4;
            for (var y = 0; y < height; y++)
            {
                Marshal.Copy(bgra, y * rowBytes, data.Scan0 + y * stride, rowBytes);
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }

        return bmp;
    }

    /// <summary>Saves a frame as PNG. Used by the automated checks to prove the seek path works.</summary>
    public static void SavePng(Bitmap frame, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        frame.Save(path, ImageFormat.Png);
    }
}
