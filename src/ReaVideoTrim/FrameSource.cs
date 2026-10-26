using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;

namespace ReaVideoTrim;

/// <summary>
/// The preview. Frames come from ffmpeg as raw BGRA, so the same decoder path serves both the
/// still-frame seek used when scrubbing and the continuous read used when playing. Playback uses
/// ffmpeg's own pacing (-re), which keeps the preview honest and avoids a hand-rolled frame clock.
/// </summary>
public sealed class FrameSource : IDisposable
{
    private Process? _process;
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
        FfmpegLocator.Resolve();
        var ci = CultureInfo.InvariantCulture;
        var time = Math.Clamp(atSeconds, 0, Math.Max(0, info.Duration - 0.001));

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
            "-ss", time.ToString("F6", ci),
            "-i", info.Path,
            "-frames:v", "1",
            "-an",
        };

        var outWidth = info.Width;
        var outHeight = info.Height;
        if (thumbnailWidth > 0 && thumbnailWidth < info.Width && info.Width > 0)
        {
            outHeight = (int)Math.Round(info.Height * (thumbnailWidth / (double)info.Width) / 2.0) * 2;
            outWidth = thumbnailWidth;
            args.AddRange(new[] { "-vf", $"scale={outWidth}:{outHeight}" });
        }

        args.AddRange(new[] { "-f", "rawvideo", "-pix_fmt", "bgra", "-" });

        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        try
        {
            using var p = Process.Start(psi);
            if (p is null)
            {
                return null;
            }

            var expected = outWidth * outHeight * 4;
            var bytes = new byte[expected];
            var read = ReadExactly(p.StandardOutput.BaseStream, bytes, expected);
            p.StandardError.ReadToEnd();
            p.WaitForExit(30000);

            if (read < expected)
            {
                return null;
            }

            return ToBitmap(bytes, outWidth, outHeight);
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

            var read = ReadExactly(p.StandardOutput.BaseStream, _buffer, _frameBytes);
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

            p.StandardError.ReadToEnd();
        }
        catch
        {
            // Already gone.
        }
    }

    public void Dispose() => Stop();

    private static int ReadExactly(Stream stream, byte[] buffer, int count)
    {
        var offset = 0;
        while (offset < count)
        {
            int n;
            try
            {
                n = stream.Read(buffer, offset, count - offset);
            }
            catch (IOException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            if (n <= 0)
            {
                break;
            }

            offset += n;
        }

        return offset;
    }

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
