using System.Collections.Concurrent;
using System.Diagnostics;
using ReaVideoTrim.Timeline;

namespace ReaVideoTrim.Ui;

/// <summary>
/// Extracts compact mono peak data from source audio away from the timeline paint path.
/// </summary>
internal sealed class TimelineWaveformCache : IDisposable
{
    private const int DecodeRate = 8000;
    private const int BinsPerSecond = 100;

    private readonly ConcurrentDictionary<string, Lazy<WaveformData?>> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _shutdown = new();

    public event Action? WaveformReady;

    public WaveformData? TryGet(MediaAsset asset)
    {
        var lazy = _cache.GetOrAdd(asset.Path, path => new Lazy<WaveformData?>(() => Decode(asset, path),
            LazyThreadSafetyMode.ExecutionAndPublication));
        if (!lazy.IsValueCreated)
        {
            _ = Task.Run(() =>
            {
                _ = lazy.Value;
                WaveformReady?.Invoke();
            }, _shutdown.Token);
            return null;
        }

        return lazy.Value;
    }

    private static WaveformData? Decode(MediaAsset asset, string path)
    {
        if (!File.Exists(path) || asset.DurationUs <= 0)
        {
            return null;
        }

        var binCount = Math.Clamp((int)Math.Ceiling(TimelineMath.ToSeconds(asset.DurationUs) * BinsPerSecond), 64, 300_000);
        var peaks = new float[binCount];
        var counts = new int[binCount];
        FfmpegLocator.Resolve();
        var psi = new ProcessStartInfo(FfmpegLocator.FfmpegPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[]
        {
            "-hide_banner", "-nostdin", "-loglevel", "error", "-i", path,
            "-map", "0:a:0", "-vn", "-ac", "1", "-ar", DecodeRate.ToString(), "-f", "s16le", "-",
        })
        {
            psi.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(psi);
            if (process is null)
            {
                return null;
            }

            var diagnostics = process.StandardError.ReadToEndAsync();
            var buffer = new byte[64 * 1024];
            long sampleIndex = 0;
            var totalSamples = Math.Max(1L, (long)Math.Round(TimelineMath.ToSeconds(asset.DurationUs) * DecodeRate));
            while (true)
            {
                var read = process.StandardOutput.BaseStream.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    break;
                }

                var usable = read - (read % 2);
                for (var offset = 0; offset < usable; offset += 2, sampleIndex++)
                {
                    var sample = Math.Abs((int)(short)(buffer[offset] | (buffer[offset + 1] << 8))) / 32768f;
                    var index = (int)Math.Min(binCount - 1, sampleIndex * binCount / totalSamples);
                    if (sample > peaks[index])
                    {
                        peaks[index] = sample;
                    }

                    counts[index]++;
                }
            }

            process.WaitForExit(15_000);
            _ = diagnostics.Result;
            return process.ExitCode == 0 && counts.Any(c => c > 0)
                ? new WaveformData(peaks, TimelineMath.ToSeconds(asset.DurationUs))
                : null;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose() => _shutdown.Cancel();

    internal sealed record WaveformData(float[] Peaks, double DurationSeconds);
}
