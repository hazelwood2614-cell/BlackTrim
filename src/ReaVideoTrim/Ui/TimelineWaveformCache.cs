using System.Diagnostics;
using ReaVideoTrim.Timeline;

namespace ReaVideoTrim.Ui;

/// <summary>
/// One asynchronous FFmpeg decode per source identity, shared by every audio clip and track that
/// references it. Paint only reads completed peak data; it never starts or waits for a process.
/// </summary>
internal sealed class TimelineWaveformCache : IDisposable
{
    private const int DecodeRate = 8000;
    private const int BinsPerSecond = 100;
    private const int MaxBins = 300_000;

    private readonly Dictionary<SourceKey, Task<WaveformData?>> _cache = new();
    private readonly SemaphoreSlim _decodeSlots = new(2, 2);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _gate = new();
    private volatile bool _disposed;

    public event Action? WaveformReady;

    public WaveformData? TryGet(MediaAsset asset)
    {
        if (_disposed || !asset.HasAudio || asset.DurationUs <= 0 || string.IsNullOrWhiteSpace(asset.Path))
        {
            return null;
        }

        var key = new SourceKey(asset.Path.ToUpperInvariant(), asset.SizeBytes, asset.MtimeTicks,
            asset.DurationUs, asset.AudioSampleRate, asset.AudioChannels);
        Task<WaveformData?> task;
        lock (_gate)
        {
            if (_disposed)
            {
                return null;
            }

            if (!_cache.TryGetValue(key, out task!))
            {
                var snapshot = asset.Clone();
                var token = _shutdown.Token;
                task = Task.Run(() => DecodeAsync(snapshot, token));
                _cache.Add(key, task);
                _ = task.ContinueWith(_ =>
                {
                    if (!_disposed)
                    {
                        WaveformReady?.Invoke();
                    }
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            }
        }

        return task.IsCompletedSuccessfully ? task.Result : null;
    }

    private async Task<WaveformData?> DecodeAsync(MediaAsset asset, CancellationToken token)
    {
        try
        {
            await _decodeSlots.WaitAsync(token).ConfigureAwait(false);
            try
            {
                return await ReadPeaksAsync(asset, token).ConfigureAwait(false);
            }
            finally
            {
                _decodeSlots.Release();
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            // Missing or undecodable media leaves the timeline usable with a placeholder.
            return null;
        }
    }

    private static async Task<WaveformData?> ReadPeaksAsync(MediaAsset asset, CancellationToken token)
    {
        if (!File.Exists(asset.Path))
        {
            return null;
        }

        var bins = (int)Math.Clamp((long)Math.Ceiling(TimelineMath.ToSeconds(asset.DurationUs) * BinsPerSecond),
            1, MaxBins);
        var peaks = new float[bins];
        var expectedSamples = Math.Max(1L, (long)((Int128)asset.DurationUs * DecodeRate / 1_000_000));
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
            "-hide_banner", "-nostdin", "-loglevel", "error", "-i", asset.Path,
            "-map", "0:a:0", "-vn", "-ac", "1", "-ar", DecodeRate.ToString(), "-f", "s16le", "-",
        })
        {
            psi.ArgumentList.Add(argument);
        }

        using var process = Process.Start(psi);
        if (process is null)
        {
            return null;
        }

        try
        {
            using var cancel = token.Register(() =>
            {
                try
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                }
                catch (Exception) { }
            });
            var diagnostics = process.StandardError.ReadToEndAsync(token);
            var buffer = new byte[64 * 1024];
            long sampleIndex = 0;
            var carry = 0;
            while (true)
            {
                var read = await process.StandardOutput.BaseStream.ReadAsync(buffer.AsMemory(carry), token)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                var length = read + carry;
                var usable = length & ~1;
                for (var offset = 0; offset < usable; offset += 2, sampleIndex++)
                {
                    var peak = Math.Abs((int)(short)(buffer[offset] | (buffer[offset + 1] << 8))) / 32768f;
                    var index = (int)Math.Min(bins - 1, (long)((Int128)sampleIndex * bins / expectedSamples));
                    peaks[index] = Math.Max(peaks[index], peak);
                }

                carry = length - usable;
                if (carry != 0)
                {
                    buffer[0] = buffer[usable];
                }
            }

            await process.WaitForExitAsync(token).ConfigureAwait(false);
            _ = await diagnostics.ConfigureAwait(false);
            return process.ExitCode == 0 && sampleIndex > 0
                ? new WaveformData(peaks, asset.DurationUs) : null;
        }
        finally
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (Exception) { }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _shutdown.Cancel();
            var tasks = Task.WhenAll(_cache.Values);
            _ = tasks.ContinueWith(_ =>
            {
                _decodeSlots.Dispose();
                _shutdown.Dispose();
            }, TaskScheduler.Default);
        }
    }

    private readonly record struct SourceKey(string Path, long SizeBytes, long MtimeTicks,
        long DurationUs, int SampleRate, int Channels);

    internal sealed class WaveformData
    {
        private readonly float[] _tree;
        private readonly int _base;
        private readonly long _durationUs;

        public WaveformData(float[] peaks, long durationUs)
        {
            Length = peaks.Length;
            _durationUs = Math.Max(1, durationUs);
            _base = 1;
            while (_base < Length)
            {
                _base *= 2;
            }

            _tree = new float[_base * 2];
            Array.Copy(peaks, 0, _tree, _base, Length);
            for (var i = _base - 1; i > 0; i--)
            {
                _tree[i] = Math.Max(_tree[i * 2], _tree[i * 2 + 1]);
            }
        }

        public int Length { get; }

        /// <summary>Peak over the source-time span represented by a screen column.</summary>
        public float PeakBetween(long startUs, long endUs)
        {
            if (Length == 0)
            {
                return 0;
            }

            var left = (int)Math.Clamp((long)((Int128)Math.Max(0, startUs) * Length / _durationUs),
                0, Length - 1);
            var right = (int)Math.Clamp((long)((Int128)Math.Max(startUs, endUs - 1) * Length / _durationUs),
                left, Length - 1);
            left += _base;
            right += _base;
            var maximum = 0f;
            while (left <= right)
            {
                if ((left & 1) != 0) maximum = Math.Max(maximum, _tree[left++]);
                if ((right & 1) == 0) maximum = Math.Max(maximum, _tree[right--]);
                left /= 2;
                right /= 2;
            }

            return maximum;
        }
    }
}
