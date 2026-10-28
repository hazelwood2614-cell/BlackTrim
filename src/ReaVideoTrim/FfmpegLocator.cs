using System.Diagnostics;

namespace ReaVideoTrim;

/// <summary>
/// Resolves the ffmpeg/ffprobe pair. FFmpeg is not vendored: it is discovered on this machine,
/// with environment overrides for portability. Nothing is downloaded or installed.
/// </summary>
public static class FfmpegLocator
{
    public static string FfmpegPath { get; private set; } = "ffmpeg.exe";
    public static string FfprobePath { get; private set; } = "ffprobe.exe";
    public static string FfmpegVersion { get; private set; } = "unknown";
    public static string FfprobeVersion { get; private set; } = "unknown";
    private static bool _resolved;
    private static readonly object Gate = new();

    public static void Resolve()
    {
        if (_resolved)
        {
            return;
        }

        // Layer decodes now run in parallel, so two threads can arrive here together; the lock keeps
        // them from probing twice and, more importantly, from reading a half-written path.
        lock (Gate)
        {
            if (_resolved)
            {
                return;
            }

            ResolveCore();
            _resolved = true;
        }
    }

    private static void ResolveCore()
    {

        FfmpegPath = Environment.GetEnvironmentVariable("REA_FFMPEG_PATH") is { Length: > 0 } ff ? ff : "ffmpeg.exe";
        FfprobePath = Environment.GetEnvironmentVariable("REA_FFPROBE_PATH") is { Length: > 0 } fp ? fp : "ffprobe.exe";

        FfmpegVersion = FirstLine(FfmpegPath, "-version");
        FfprobeVersion = FirstLine(FfprobePath, "-version");
    }

    private static string FirstLine(string exe, string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo(exe, arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p is null)
            {
                return "not found";
            }

            var line = p.StandardOutput.ReadLine();
            p.WaitForExit(10000);
            return string.IsNullOrWhiteSpace(line) ? "not found" : line.Trim();
        }
        catch (Exception ex)
        {
            return "not found (" + ex.GetType().Name + ")";
        }
    }
}
