using System.Collections.Concurrent;
using System.Drawing;
using ReaVideoTrim.Timeline;

namespace ReaVideoTrim;

/// <summary>
/// Bounded asynchronous boundary for media inspection and still-frame extraction.
///
/// The live CapCut analysis confirmed the same FFmpeg demux/decode stages that this application
/// already uses at its process boundary (open input, find stream information, seek, decode a
/// frame). We intentionally keep that boundary process-based rather than loading CapCut's private
/// DLLs. All potentially expensive work is scheduled away from the WinForms paint and input paths.
/// </summary>
internal sealed class MediaPipelineService : IDisposable
{
    private readonly SemaphoreSlim _slots = new(2, 2);
    private readonly ConcurrentDictionary<string, Task<MediaInfo?>> _probes = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _shutdown = new();
    private bool _disposed;

    public async Task<MediaInfo?> ProbeAsync(string path, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        var fullPath = Path.GetFullPath(path);
        var task = _probes.GetOrAdd(fullPath, ProbeCoreAsync);
        return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<Bitmap?> GenerateThumbnailAsync(
        MediaInfo info,
        long sourceTimeUs,
        int width,
        int height,
        CancellationToken cancellationToken = default)
    {
        if (width <= 0 || height <= 0 || info.Duration <= 0 || !File.Exists(info.Path))
        {
            return null;
        }

        await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // FrameSource uses FFmpeg's fast input-side -ss seek and scales the decoded frame before
            // returning BGRA pixels. The synchronous decoder is kept intact; only its scheduling is
            // moved off the UI thread here.
            return await Task.Run(
                () => FrameSource.GrabFrame(info, TimelineMath.ToSeconds(Math.Max(0, sourceTimeUs)), width, height),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _slots.Release();
        }
    }

    private async Task<MediaInfo?> ProbeCoreAsync(string path)
    {
        try
        {
            await _slots.WaitAsync(_shutdown.Token).ConfigureAwait(false);
            try
            {
                return await Task.Run(() =>
                {
                    try
                    {
                        return MediaProbe.Inspect(path);
                    }
                    catch
                    {
                        return null;
                    }
                }, _shutdown.Token).ConfigureAwait(false);
            }
            finally
            {
                _slots.Release();
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _shutdown.Cancel();
        _slots.Dispose();
        _shutdown.Dispose();
    }
}
