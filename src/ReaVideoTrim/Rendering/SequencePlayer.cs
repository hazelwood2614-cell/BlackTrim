using System.Drawing;

namespace ReaVideoTrim.Rendering;

/// <summary>
/// Real-time playback of a rendered proxy, paced by the wall clock rather than by timer ticks.
///
/// A decoder reading straight into the UI thread has two failure modes, both seen in testing: the
/// picture races ahead whenever the pipe already holds frames (the first second after a seek), and a
/// read that blocks to wait for the next frame freezes the window for its duration. So frames are
/// pulled on a background thread into a small bounded queue, and the UI asks for "the newest frame
/// that is due at time T" and drops the stale ones. The clock decides what is shown; the decoder
/// only has to keep up.
/// </summary>
public sealed class SequencePlayer : IDisposable
{
    /// <summary>Three frames of look-ahead: enough to absorb jitter, small enough to stay in sync.</summary>
    private const int MaxQueued = 3;

    private readonly object _gate = new();
    private readonly Queue<(Bitmap Frame, long Index)> _queue = new();
    private readonly FrameSource _source;
    private readonly Thread _thread;
    private readonly double _startSeconds;
    private readonly double _fps;
    private readonly long _startFrameIndex;

    private bool _disposed;
    private bool _readerDone;

    public SequencePlayer(MediaInfo proxy, double fromSeconds, double fps, long startFrameIndex)
    {
        _source = FrameSource.Start(proxy, fromSeconds);
        _startSeconds = fromSeconds;
        _fps = Math.Max(1.0, fps);
        _startFrameIndex = startFrameIndex;
        _thread = new Thread(ReadLoop) { IsBackground = true, Name = "sequence-player" };
        _thread.Start();
    }

    /// <summary>True once the decoder has produced everything it is going to.</summary>
    public bool Finished
    {
        get
        {
            lock (_gate)
            {
                return _readerDone && _queue.Count == 0;
            }
        }
    }

    /// <summary>
    /// Returns the newest frame whose presentation time is at or before <paramref name="targetSeconds"/>,
    /// or null when the next frame is still in the future. The caller owns the returned bitmap.
    /// </summary>
    public Bitmap? TakeDue(double targetSeconds, out long frameIndex)
    {
        frameIndex = -1;
        Bitmap? candidate = null;

        lock (_gate)
        {
            while (_queue.Count > 0)
            {
                var (frame, index) = _queue.Peek();
                if (TimeOf(index) > targetSeconds)
                {
                    break;
                }

                _queue.Dequeue();
                Monitor.PulseAll(_gate);

                candidate?.Dispose();
                candidate = frame;
                frameIndex = index;
            }
        }

        return candidate;
    }

    private double TimeOf(long index) => _startSeconds + (index - _startFrameIndex) / _fps;

    private void ReadLoop()
    {
        var index = _startFrameIndex;
        try
        {
            while (true)
            {
                var frame = _source.TryReadFrame();
                if (frame is null)
                {
                    break;
                }

                lock (_gate)
                {
                    while (_queue.Count >= MaxQueued && !_disposed)
                    {
                        Monitor.Wait(_gate);
                    }

                    if (_disposed)
                    {
                        frame.Dispose();
                        return;
                    }

                    _queue.Enqueue((frame, index));
                    Monitor.PulseAll(_gate);
                }

                index++;
            }
        }
        catch
        {
            // A decoder that dies ends playback; the UI reports the end of the sequence.
        }
        finally
        {
            lock (_gate)
            {
                _readerDone = true;
                Monitor.PulseAll(_gate);
            }
        }
    }

    public void Dispose()
    {
        List<Bitmap> leftovers;
        lock (_gate)
        {
            _disposed = true;
            leftovers = _queue.Select(q => q.Frame).ToList();
            _queue.Clear();
            Monitor.PulseAll(_gate);
        }

        foreach (var frame in leftovers)
        {
            frame.Dispose();
        }

        _source.Dispose();
        _thread.Join(TimeSpan.FromSeconds(2));
    }
}
