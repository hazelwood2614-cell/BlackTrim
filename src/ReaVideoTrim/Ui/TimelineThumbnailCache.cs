using System.Collections.Concurrent;
using System.Drawing;
using ReaVideoTrim.Timeline;

namespace ReaVideoTrim.Ui;

/// <summary>
/// Decodes small timeline thumbnails away from the paint path and keeps a bounded in-memory cache.
/// Keys use source time rather than timeline time so trims and splits show the correct source frame.
/// </summary>
internal sealed class TimelineThumbnailCache : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<ThumbnailKey, Bitmap> _frames = new();
    private readonly ConcurrentDictionary<string, Lazy<MediaInfo?>> _probes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<ThumbnailKey> _pending = new();
    private readonly Queue<ThumbnailKey> _order = new();
    private readonly SemaphoreSlim _workers = new(2, 2);
    private bool _disposed;

    private const int Capacity = 96;

    public event Action? ThumbnailReady;

    public Bitmap? TryGet(MediaAsset asset, long sourceTimeUs, int width, int height)
    {
        var key = MakeKey(asset, sourceTimeUs, width, height);
        lock (_gate)
        {
            if (_frames.TryGetValue(key, out var frame))
            {
                return (Bitmap)frame.Clone();
            }
        }

        Request(asset, key);
        return null;
    }

    private void Request(MediaAsset asset, ThumbnailKey key)
    {
        lock (_gate)
        {
            if (_disposed || _frames.ContainsKey(key) || !_pending.Add(key))
            {
                return;
            }
        }

        _ = Task.Run(async () =>
        {
            Bitmap? frame = null;
            try
            {
                await _workers.WaitAsync().ConfigureAwait(false);
                try
                {
                    var info = GetInfo(asset.Path);
                    if (info is not null)
                    {
                        frame = FrameSource.GrabFrame(
                            info,
                            TimelineMath.ToSeconds(key.SourceTimeUs),
                            key.Width,
                            key.Height);
                    }
                }
                finally
                {
                    _workers.Release();
                }

                lock (_gate)
                {
                    _pending.Remove(key);
                    if (_disposed)
                    {
                        frame?.Dispose();
                        return;
                    }

                    if (frame is not null)
                    {
                        _frames[key] = frame;
                        _order.Enqueue(key);
                        while (_frames.Count > Capacity && _order.TryDequeue(out var oldest))
                        {
                            if (_frames.Remove(oldest, out var stale))
                            {
                                stale.Dispose();
                            }
                        }

                        frame = null;
                    }
                }

                ThumbnailReady?.Invoke();
            }
            catch
            {
                lock (_gate)
                {
                    _pending.Remove(key);
                }
            }
            finally
            {
                frame?.Dispose();
            }
        });
    }

    private MediaInfo? GetInfo(string path)
    {
        var probe = _probes.GetOrAdd(path, value => new Lazy<MediaInfo?>(() =>
        {
            try
            {
                return File.Exists(value) ? MediaProbe.Inspect(value) : null;
            }
            catch
            {
                return null;
            }
        }, LazyThreadSafetyMode.ExecutionAndPublication));
        return probe.Value;
    }

    private static ThumbnailKey MakeKey(MediaAsset asset, long sourceTimeUs, int width, int height)
    {
        var frameUs = asset.FpsNum > 0
            ? TimelineMath.FrameDurationUs(asset.FpsNum, asset.FpsDen)
            : 33_333L;
        var snapped = frameUs > 0
            ? Math.Clamp((sourceTimeUs + frameUs / 2) / frameUs * frameUs, 0, Math.Max(0, asset.DurationUs - 1))
            : Math.Max(0, sourceTimeUs);
        return new ThumbnailKey(asset.Id, snapped, Math.Clamp(width, 24, 320), Math.Clamp(height, 24, 120));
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
            foreach (var frame in _frames.Values)
            {
                frame.Dispose();
            }

            _frames.Clear();
            _pending.Clear();
        }

        _workers.Dispose();
    }

    private readonly record struct ThumbnailKey(string AssetId, long SourceTimeUs, int Width, int Height);
}
