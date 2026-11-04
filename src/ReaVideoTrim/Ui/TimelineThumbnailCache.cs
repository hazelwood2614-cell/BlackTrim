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
    private readonly MediaPipelineService _media = new();
    private readonly HashSet<ThumbnailKey> _pending = new();
    private readonly Queue<ThumbnailKey> _order = new();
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

        _ = BuildAsync(asset, key);
    }

    private async Task BuildAsync(MediaAsset asset, ThumbnailKey key)
    {
        Bitmap? frame = null;
        try
        {
            var info = await _media.ProbeAsync(asset.Path).ConfigureAwait(false);
            if (info is not null)
            {
                frame = await _media.GenerateThumbnailAsync(
                    info,
                    key.SourceTimeUs,
                    key.Width,
                    key.Height).ConfigureAwait(false);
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

        _media.Dispose();
    }

    private readonly record struct ThumbnailKey(string AssetId, long SourceTimeUs, int Width, int Height);
}
