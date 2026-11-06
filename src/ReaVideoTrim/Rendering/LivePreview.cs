using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using ReaVideoTrim.Timeline;

namespace ReaVideoTrim.Rendering;

/// <summary>
/// Timeline playback through the export's own graph.
///
/// The preview used to decode each layer separately for every frame: an ffmpeg process, a seek and a
/// scale per layer, per frame. Profiling put that at about 177 ms for one 1080p layer - roughly 5.6 fps
/// - with only 7 ms of it spent compositing and 3 ms spent starting the process. The cost was the
/// seek-and-restart, repeated 30 times a second.
///
/// A single run of <see cref="RenderPlanBuilder.BuildPreviewRange"/> decodes the range sequentially
/// through the same segments, placements and overlay order as the export, and that graph was measured
/// at 90 fps for two 1080p layers into a 1920x1080 pipe. This class owns one such process, reads its
/// raw frames into a small bounded queue of reused buffers, and hands the caller the newest frame that
/// is not ahead of the clock. Frames that arrive too late are dropped rather than queued, so a slow
/// moment costs picture quality rather than audio sync.
/// </summary>
public sealed class LivePreview : IDisposable
{
    /// <summary>
    /// Frames the reader may run ahead of the consumer. Deep enough to ride out a scheduling hiccup,
    /// shallow enough that a dropped frame is at most a third of a frame late - and it is what paces
    /// the decoder, which would otherwise race through the whole range and fill memory with bitmaps
    /// nobody displays.
    /// </summary>
    private const int QueueCapacity = 3;

    /// <summary>A frame read that takes longer than this means the decoder is wedged, not slow.</summary>
    private const int FrameReadTimeoutMs = 20000;

    private readonly Process _process;
    private readonly Thread _reader;
    private readonly Queue<Buffer> _ready = new();
    private readonly Stack<byte[]> _free = new();
    private readonly object _gate = new();
    private readonly int _frameBytes;
    private readonly long _frameUs;
    private readonly long _startFrame;
    private readonly CanvasSpec _canvas;
    private readonly int _totalFrames;

    private volatile bool _stopping;
    private volatile string? _readError;
    private int _framesRead;
    private long _readTicks;
    private long _waitTicks;
    private int _waitCount;

    /// <summary>Time spent inside pipe reads, and time spent waiting for a free buffer or for room.</summary>
    public double ReadMs => _readTicks * 1000.0 / Stopwatch.Frequency;

    public double WaitMs => _waitTicks * 1000.0 / Stopwatch.Frequency;

    public int WaitCount => _waitCount;

    private LivePreview(Process process, long startFrame, CanvasSpec canvas, long frameUs, int width, int height, int totalFrames, int bufferPool)
    {
        _process = process;
        _startFrame = startFrame;
        _canvas = canvas;
        _frameUs = frameUs;
        Width = width;
        Height = height;
        _totalFrames = totalFrames;
        _frameBytes = width * height * 4;
        for (var i = 0; i < bufferPool; i++)
        {
            _free.Push(new byte[_frameBytes]);
        }

        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "preview-decode" };
        _reader.Start();
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>Frames the decoder has produced so far.</summary>
    public int FramesRead => Volatile.Read(ref _framesRead);

    /// <summary>Frames <see cref="TryTakeFrame"/> returned to the caller.</summary>
    public int FramesShown { get; private set; }

    /// <summary>Frames that were ready but already behind the clock when the caller asked.</summary>
    public int FramesDropped { get; private set; }

    /// <summary>Calls that found no frame at the clock position: the picture held the previous one.</summary>
    public int Underruns { get; private set; }

    /// <summary>Why the decoder stopped, when it stopped early.</summary>
    public string? Error => _readError;

    public bool Ended { get; private set; }

    /// <summary>
    /// Starts a run from <paramref name="startUs"/> to the end of the sequence, or until the caller
    /// disposes it. Returns null with a reason when the graph could not be started, which the caller
    /// treats as "fall back to still-frame compositing" rather than as a failure to show anything.
    /// </summary>
    public static LivePreview? Start(ProjectFile project, long startUs, int width, int height, out string error)
    {
        error = string.Empty;
        var canvas = project.Canvas;
        var frameUs = TimelineMath.FrameDurationUs(canvas.FpsNum, canvas.FpsDen);
        if (frameUs <= 0)
        {
            error = "the canvas frame rate is not usable";
            return null;
        }

        var startFrame = SequenceEvaluator.FrameIndexAt(Math.Max(0, startUs), canvas);
        RenderPlan plan;
        try
        {
            plan = RenderPlanBuilder.BuildPreviewRange(project, startFrame, null, width, height);
        }
        catch (RenderPlanException ex)
        {
            error = ex.Message;
            return null;
        }

        var totalFrames = plan.Segments.Sum(s => s.FrameCount);
        if (totalFrames <= 0)
        {
            error = "the range has no frames";
            return null;
        }

        FfmpegLocator.Resolve();
        var psi = new ProcessStartInfo(FfmpegLocator.FfmpegPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var argument in plan.Arguments)
        {
            psi.ArgumentList.Add(argument);
        }

        Process? process;
        try
        {
            process = Process.Start(psi);
        }
        catch (Exception ex)
        {
            error = "the preview decoder could not start: " + ex.Message;
            return null;
        }

        if (process is null)
        {
            error = "the preview decoder could not start";
            return null;
        }

        // Drained from the start: a decoder that fills its stderr pipe would block and never produce
        // the frames this reads from stdout. That exact deadlock cost this project an afternoon.
        var diagnostics = process.StandardError.ReadToEndAsync();
        _ = diagnostics.ContinueWith(t => { _ = t.Exception; }, TaskScheduler.Default);

        // Queue depth, plus the one being filled, plus the one the consumer is converting, plus slack.
        // Sizing this to exactly the queue left the reader waiting for a free buffer on every frame,
        // which showed up as the decoder idling half its time and capped playback at 31 fps.
        var live = new LivePreview(process, startFrame, canvas, frameUs, width, height,
            totalFrames, QueueCapacity + 4);
        return live;
    }

    /// <summary>
    /// The newest frame at or before <paramref name="targetUs"/>, or null when none has arrived yet
    /// (the caller keeps showing the previous frame rather than flashing black).
    /// </summary>
    public bool TryTakeFrame(long targetUs, out Bitmap? frame)
    {
        frame = null;
        byte[]? chosen = null;
        var chosenUs = 0L;
        var queuedAhead = false;
        lock (_gate)
        {
            var tolerance = _frameUs / 2;
            while (_ready.Count > 0 && _ready.Peek().TimeUs <= targetUs + tolerance)
            {
                var buffer = _ready.Dequeue();
                if (chosen is not null)
                {
                    // A frame that is ready but older than the one being handed over has missed its
                    // slot: the clock is past it. Dropping it keeps the queue draining.
                    FramesDropped++;
                    _free.Push(chosen);
                }

                chosen = buffer.Data;
                chosenUs = buffer.TimeUs;
            }

            queuedAhead = _ready.Count > 0;
            if (chosen is null)
            {
                // Two different situations, and only one is a problem: a frame is waiting but it is
                // ahead of the clock (nothing to show yet at this instant), or nothing is queued at all
                // because the decoder has not caught up.
                if (!queuedAhead)
                {
                    Underruns++;
                }

                Monitor.PulseAll(_gate);
                return false;
            }

            Monitor.PulseAll(_gate);
        }

        frame = FrameSource.FromBgra(chosen, Width, Height);
        LastFrameUs = chosenUs;
        FramesShown++;
        lock (_gate)
        {
            _free.Push(chosen);
            Monitor.PulseAll(_gate);
        }

        return true;
    }

    /// <summary>Timeline time of the frame most recently handed out, for measuring picture lag.</summary>
    public long LastFrameUs { get; private set; }

    /// <summary>Timeline position of the frame <paramref name="index"/> of this run.</summary>
    public long TimeOfFrame(int index) => SequenceEvaluator.FrameStartUs(_startFrame + index, _canvas);

    private sealed record Buffer(byte[] Data, long TimeUs);

    private void ReadLoop()
    {
        var stream = _process.StandardOutput.BaseStream;
        var index = 0;
        try
        {
            while (!_stopping && index < _totalFrames)
            {
                byte[] data;
                var waitStart = Stopwatch.GetTimestamp();
                lock (_gate)
                {
                    // Bounded queue: wait for a buffer and for room. This is what keeps the decoder at
                    // the speed the screen consumes, instead of racing ahead of the clock.
                    while (!_stopping && (_free.Count == 0 || _ready.Count >= QueueCapacity))
                    {
                        // Short timeout: a pulse that arrives just before this thread waits is lost, and
                        // a long timeout turned that into a visible stall in the frame rate.
                        Monitor.Wait(_gate, 10);
                        _waitCount++;
                        if (_process.HasExited && _free.Count == 0 && _ready.Count == 0)
                        {
                            return;
                        }
                    }

                    if (_stopping)
                    {
                        return;
                    }

                    data = _free.Pop();
                }

                Interlocked.Add(ref _waitTicks, Stopwatch.GetTimestamp() - waitStart);

                var readStart = Stopwatch.GetTimestamp();
                var ok = ReadFrame(stream, data);
                Interlocked.Add(ref _readTicks, Stopwatch.GetTimestamp() - readStart);
                if (!ok)
                {
                    Ended = true;
                    return;
                }

                // Calculate each timestamp from its absolute rational frame index. Repeatedly adding
                // a rounded duration drifts on rates such as 30000/1001.
                var timeUs = TimeOfFrame(index);
                lock (_gate)
                {
                    _ready.Enqueue(new Buffer(data, timeUs));
                    Monitor.PulseAll(_gate);
                }

                index++;
                Volatile.Write(ref _framesRead, index);
            }

            Ended = true;
        }
        catch (Exception ex)
        {
            _readError = ex.Message;
        }
    }

    private bool ReadFrame(Stream stream, byte[] buffer)
    {
        var offset = 0;
        var deadline = Environment.TickCount64 + FrameReadTimeoutMs;
        while (offset < _frameBytes)
        {
            if (_stopping)
            {
                return false;
            }

            int n;
            try
            {
                var pending = stream.ReadAsync(buffer, offset, _frameBytes - offset);
                var remaining = (int)Math.Max(1, deadline - Environment.TickCount64);
                if (!pending.Wait(remaining))
                {
                    _readError = string.Format(CultureInfo.InvariantCulture,
                        "the preview decoder produced no frame for {0} ms", FrameReadTimeoutMs);
                    Kill();
                    return false;
                }

                n = pending.Result;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or AggregateException)
            {
                return false;
            }

            if (n <= 0)
            {
                return false;
            }

            offset += n;
        }

        return true;
    }

    private void Kill()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Already gone.
        }
    }

    public void Dispose()
    {
        _stopping = true;
        lock (_gate)
        {
            Monitor.PulseAll(_gate);
        }

        Kill();
        if (!_reader.Join(2000))
        {
            // A reader stuck in a pipe read is left to finish; it is a background thread and the
            // process it reads from has already been killed, which ends the read.
            _readError ??= "the decoder thread did not stop in time";
        }

        _process.Dispose();
    }
}
