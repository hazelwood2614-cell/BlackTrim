using System.Runtime.InteropServices;

namespace ReaVideoTrim.Ui;

/// <summary>
/// Plays the rendered preview audio through waveOut and reports where the device has got to.
///
/// The point of this class is the position, not the sound: the playhead is driven by the sample the
/// sound card has actually played, so the picture cannot drift away from the audio over a long take.
/// The file was mixed by the export graph, so timings, fades and track mutes are already applied.
///
/// Buffering: a small ring of fixed-size buffers (100 ms each, three in flight) written ahead of the
/// device. That is 300 ms of latency between a Play command and the last sample leaving the speaker,
/// which is also the granularity at which a seek can take effect. Both numbers are reported so
/// callers can measure them rather than guess.
/// </summary>
public sealed class AudioPlayer : IDisposable
{
    private const int ChunkMilliseconds = 100;

    private const int BuffersInFlight = 3;

    private const uint WAVE_MAPPER = 0xFFFFFFFF;

    private const uint WHDR_DONE = 0x00000001;
    private const uint WHDR_PREPARED = 0x00000002;

    private const uint TIME_SAMPLES = 0x0002;
    private const uint TIME_BYTES = 0x0004;

    /// <summary>Channel count times two, for converting a device position reported in bytes.</summary>
    private int _sampleBytesPerFrame;

    private const int WaveHeaderSize = 48;

    private readonly object _gate = new();

    private short[] _samples = Array.Empty<short>();
    private int _sampleRate;
    private int _channels;
    private long _totalFrames;
    private long _anchorFrame;
    private long _cursorFrame;

    private IntPtr _device;
    private readonly List<Buffer> _buffers = new();
    private Thread? _feeder;
    private volatile bool _feeding;
    private volatile bool _isPlaying;

    // The device's finished-sample count, published by the feeder. See PositionUs for why the UI thread
    // must not read it through the lock.
    private long _publishedDeviceFrames;

    public bool IsOpen => _device != IntPtr.Zero;

    public bool HasAudio => _totalFrames > 0;

    public long TotalFrames => _totalFrames;

    /// <summary>The frame playback is anchored to, for diagnostics.</summary>
    public long AnchorFrames => Volatile.Read(ref _anchorFrame);

    /// <summary>The device sample count the feeder last published, for diagnostics.</summary>
    public long PublishedDeviceFrames => Volatile.Read(ref _publishedDeviceFrames);

    public int SampleRate => _sampleRate;

    public bool IsPlaying => _isPlaying;

    /// <summary>Why the device could not be opened, if it could not be.</summary>
    public string LastError { get; private set; } = string.Empty;

    /// <summary>
    /// Timeline position of the sample the device has finished playing.
    ///
    /// Read without the lock on purpose. The UI thread asks for this on every playback tick, and taking
    /// <c>_gate</c> for it made the playhead wait on the feeder thread, which polls the device every
    /// 5 ms to keep 400 ms of audio queued. Measured on the workspace that was a 127 ms average wait per
    /// tick (552 ms worst), so the message loop spent most of playback inside this property and a
    /// toolbar command could take seconds to be handled. The feeder publishes the device count instead,
    /// which makes this a field read; the value is at most one feeder poll (5 ms) old, well under a
    /// frame at 30 fps.
    /// </summary>
    public long PositionUs
    {
        get
        {
            if (_sampleRate <= 0)
            {
                return 0;
            }

            var frame = _isPlaying
                ? _anchorFrame + Volatile.Read(ref _publishedDeviceFrames)
                : Volatile.Read(ref _cursorFrame);
            frame = Math.Clamp(frame, 0, Math.Max(0, _totalFrames));
            return (long)((Int128)frame * 1_000_000 / _sampleRate);
        }
    }

    /// <summary>Audio queued ahead of the device, in seconds: the seek and stop granularity.</summary>
    public double BufferedSeconds => BuffersInFlight * ChunkMilliseconds / 1000.0;

    /// <summary>
    /// How many buffers the device has not finished with. Three queued buffers is a full device queue;
    /// zero means the feeder is not keeping it fed, which is a different problem from a device that
    /// holds the audio and never plays it.
    /// </summary>
    public int QueuedBuffers
    {
        get
        {
            lock (_gate)
            {
                var queued = 0;
                foreach (var buffer in _buffers)
                {
                    if (!buffer.Done && (Marshal.ReadInt32(buffer.Header, 24) & WHDR_DONE) == 0)
                    {
                        queued++;
                    }
                }

                return queued;
            }
        }
    }

    /// <summary>Samples the device has played since the last reset.</summary>
    private long DeviceFrames() => DeviceFrames(_device);

    /// <summary>Samples the device has played, for a device handle the caller already holds.</summary>
    private long DeviceFrames(IntPtr device)
    {
        if (device == IntPtr.Zero)
        {
            return 0;
        }

        // wType is an INPUT field on MMTIME: the caller has to say which unit it wants. It was left at
        // zero, the driver had nothing to answer with, and every call came back as 'not TIME_SAMPLES'
        // and was reported as a position of zero. The playhead follows this value, so playback froze at
        // the position it started from while the status still said 'playing' - the picture never moved
        // even though the audio device was rendering normally.
        var time = default(MmTime);
        time.Type = TIME_SAMPLES;
        var size = Marshal.SizeOf<MmTime>();
        if (waveOutGetPosition(device, ref time, size) != 0)
        {
            return 0;
        }

        if (time.Type == TIME_SAMPLES)
        {
            return time.Value;
        }

        // Some drivers answer in bytes instead, which converts exactly for 16-bit frames.
        if (time.Type == TIME_BYTES && _sampleBytesPerFrame > 0)
        {
            return time.Value / _sampleBytesPerFrame;
        }

        return 0;
    }

    /// <summary>Device position in microseconds, for latency and drift measurements.</summary>
    public long DevicePositionUs
    {
        get
        {
            lock (_gate)
            {
                return _sampleRate > 0 ? (long)((Int128)DeviceFrames() * 1_000_000 / _sampleRate) : 0;
            }
        }
    }

    /// <summary>Loads PCM samples. Call <see cref="Open"/> first; it is called on demand otherwise.</summary>
    public void Load(short[] samples, int sampleRate, int channels)
    {
        lock (_gate)
        {
            StopLocked();
            _samples = samples;
            _sampleRate = sampleRate;
            _channels = Math.Max(1, channels);
            _sampleBytesPerFrame = _channels * 2;
            _totalFrames = _samples.Length / _channels;
            _cursorFrame = 0;
            _anchorFrame = 0;
        }

        Open();
    }

    public bool Open()
    {
        lock (_gate)
        {
            if (_device != IntPtr.Zero)
            {
                return true;
            }

            if (_sampleRate <= 0)
            {
                return false;
            }

            var format = new WaveFormatEx
            {
                FormatTag = 1, // WAVE_FORMAT_PCM
                Channels = (ushort)_channels,
                SamplesPerSecond = (uint)_sampleRate,
                BitsPerSample = 16,
                BlockAlign = (ushort)(_channels * 2),
                AvgBytesPerSecond = (uint)(_sampleRate * _channels * 2),
                ExtraSize = 0,
            };

            var result = waveOutOpen(out var handle, WAVE_MAPPER, ref format, IntPtr.Zero, IntPtr.Zero, 0);
            if (result != 0)
            {
                LastError = $"waveOutOpen failed with code {result}";
                return false;
            }

            _device = handle;
            AllocateBuffersLocked();
            return true;
        }
    }

    /// <summary>Starts (or resumes) playback from the current position.</summary>
    public bool Play()
    {
        lock (_gate)
        {
            if (_totalFrames <= 0 || _sampleRate <= 0)
            {
                return false;
            }

            if (_cursorFrame >= _totalFrames)
            {
                _cursorFrame = 0;
            }

            if (!OpenLocked())
            {
                return false;
            }

            waveOutReset(_device);
            _anchorFrame = _cursorFrame;
            Volatile.Write(ref _publishedDeviceFrames, 0);
            _isPlaying = true;
            _feeding = true;
            _feeder = new Thread(Feed) { IsBackground = true, Name = "preview-audio" };
            _feeder.Start();
            return true;
        }
    }

    /// <summary>Stops the device and remembers where it was.</summary>
    public void Pause()
    {
        lock (_gate)
        {
            if (!_isPlaying)
            {
                return;
            }

            _cursorFrame = Math.Clamp(_anchorFrame + DeviceFrames(), 0, _totalFrames);
            StopLocked();
        }
    }

    /// <summary>Moves the play position, continuing playback if it was playing.</summary>
    public void SeekUs(long atUs)
    {
        lock (_gate)
        {
            var frame = _sampleRate > 0
                ? (long)((Int128)Math.Max(0, atUs) * _sampleRate / 1_000_000)
                : 0;
            _cursorFrame = Math.Clamp(frame, 0, Math.Max(0, _totalFrames));
            _anchorFrame = _cursorFrame;
            Volatile.Write(ref _publishedDeviceFrames, 0);

            if (_isPlaying)
            {
                Pause();
                Play();
            }
        }
    }

    /// <summary>Gives up the device. Safe to call repeatedly.</summary>
    public void Close()
    {
        lock (_gate)
        {
            StopLocked();
            if (_device != IntPtr.Zero)
            {
                foreach (var buffer in _buffers)
                {
                    waveOutUnprepareHeader(_device, buffer.Header, WaveHeaderSize);
                }

                waveOutClose(_device);
                _device = IntPtr.Zero;
            }

            foreach (var buffer in _buffers)
            {
                buffer.Free();
            }

            _buffers.Clear();
        }
    }

    private void StopLocked()
    {
        _feeding = false;
        var feeder = _feeder;
        _feeder = null;
        if (feeder is not null && feeder.IsAlive && feeder != Thread.CurrentThread)
        {
            feeder.Join(500);
        }

        _isPlaying = false;
        if (_device != IntPtr.Zero)
        {
            waveOutReset(_device);
            foreach (var buffer in _buffers)
            {
                buffer.Done = true;
            }
        }
    }

    private bool OpenLocked() => _device != IntPtr.Zero || Open();

    private void AllocateBuffersLocked()
    {
        var framesPerChunk = Math.Max(1, _sampleRate * ChunkMilliseconds / 1000);
        for (var i = 0; i < BuffersInFlight; i++)
        {
            var buffer = new Buffer(framesPerChunk * _channels * 2);
            var prepared = waveOutPrepareHeader(_device, buffer.Header, WaveHeaderSize);
            if (prepared != 0)
            {
                // Unchecked, a failed prepare only showed up much later as WAVERR_UNPREPARED on every
                // write. Name it here instead.
                LastError = $"waveOutPrepareHeader failed with code {prepared}";
                _feeding = false;
                return;
            }

            _buffers.Add(buffer);
        }
    }

    /// <summary>
    /// Keeps the device fed. Runs until paused, stopped or the samples run out; the device position is
    /// what the playhead follows, so a late refill shows up as a stall rather than as silent drift.
    /// </summary>
    private void Feed()
    {
        var framesPerChunk = Math.Max(1, _sampleRate * ChunkMilliseconds / 1000);
        while (true)
        {
            var feeding = false;
            IntPtr device;
            lock (_gate)
            {
                feeding = _feeding;
                device = _device;
            }

            if (!feeding || device == IntPtr.Zero)
            {
                return;
            }

            // Published outside the lock: this is the value the UI thread follows the playhead with, and
            // the query is a device call the UI thread must not have to wait behind.
            Volatile.Write(ref _publishedDeviceFrames, DeviceFrames(device));

            Buffer? free = null;
            lock (_gate)
            {
                if (_device != device)
                {
                    // The device was replaced or closed under us while the position was read.
                    continue;
                }

                foreach (var buffer in _buffers)
                {
                    // A buffer is reusable once the device has finished with it; an unused one is free
                    // immediately, which is how the first three writes happen.
                    var flags = Marshal.ReadInt32(buffer.Header, 24);
                    if (buffer.Done || (flags & WHDR_DONE) != 0)
                    {
                        // A buffer the device has finished with must still be prepared to be queued
                        // again; named here so a broken prepare is never mistaken for a device that
                        // simply will not play.
                        if ((flags & WHDR_PREPARED) == 0)
                        {
                            LastError = "a queued buffer lost its WHDR_PREPARED flag";
                        }

                        free = buffer;
                        break;
                    }
                }

                if (free is not null)
                {
                    if (_cursorFrame >= _totalFrames)
                    {
                        // Nothing left to write: the device drains and playback ends.
                        _feeding = false;
                        _isPlaying = false;
                        _cursorFrame = _totalFrames;
                        return;
                    }

                    var frames = (int)Math.Min(framesPerChunk, _totalFrames - _cursorFrame);
                    var bytes = frames * _channels * 2;
                    free.Fill(_samples, _cursorFrame, frames, _channels, bytes);
                    _cursorFrame += frames;
                    free.Done = false;
                    // The DONE bit is the device's "finished" flag; clearing it before re-queueing keeps the
                    // reuse test above meaningful. Clear that bit only, and keep WHDR_PREPARED.
                    //
                    // Writing 0 over the whole field removed the prepared bit as well, so waveOutWrite
                    // failed with 34 (WAVERR_UNPREPARED) on every buffer: the device took no audio, its
                    // position never advanced past the first chunk or two, and the playhead - which
                    // follows that position - stood still for the whole of playback while the status
                    // still said 'playing'. Measured on this machine: transport stuck at 00:00:00:03
                    // for seven seconds.
                    var flagsNow = Marshal.ReadInt32(free.Header, 24);
                    Marshal.WriteInt32(free.Header, 24, flagsNow & ~(int)WHDR_DONE);
                    var written = waveOutWrite(_device, free.Header, WaveHeaderSize);
                    if (written != 0)
                    {
                        // A failed write used to be invisible: the feeder kept queueing into a device
                        // that was not taking the audio, and playback looked healthy while the position
                        // never moved. Report it and stop feeding.
                        LastError = $"waveOutWrite failed with code {written}";
                        _feeding = false;
                        _isPlaying = false;
                        return;
                    }
                }
            }

            if (free is null)
            {
                // Every buffer is queued: wait outside the lock, otherwise the UI thread's Play/Pause and
                // position reads queue up behind this sleep.
                Thread.Sleep(5);
            }
        }
    }

    public void Dispose() => Close();

    private sealed class Buffer
    {
        public Buffer(int size)
        {
            Data = Marshal.AllocHGlobal(size);
            Header = Marshal.AllocHGlobal(WaveHeaderSize);
            Size = size;
            for (var i = 0; i < WaveHeaderSize; i++)
            {
                Marshal.WriteByte(Header, i, 0);
            }

            Marshal.WriteIntPtr(Header, 0, Data);          // lpData
            Marshal.WriteInt32(Header, 8, size);           // dwBufferLength
            Marshal.WriteInt32(Header, 24, 0); // dwFlags: waveOutPrepareHeader adds WHDR_PREPARED here
            Done = true;
        }

        public IntPtr Data { get; }

        public IntPtr Header { get; }

        public int Size { get; }

        public bool Done { get; set; }

        public void Fill(short[] samples, long startFrame, int frames, int channels, int bytes)
        {
            var offset = startFrame * channels;
            Marshal.Copy(samples, (int)offset, Data, bytes / 2);
            // dwBufferLength must match the samples written for the final, shorter chunk.
            Marshal.WriteInt32(Header, 8, bytes);
        }

        public void Free()
        {
            if (Data != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(Data);
            }

            if (Header != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(Header);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveFormatEx
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSecond;
        public uint AvgBytesPerSecond;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort ExtraSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MmTime
    {
        public uint Type;
        public uint Value;
        public uint Padding;
    }

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutOpen(out IntPtr device, uint deviceId, ref WaveFormatEx format,
        IntPtr callback, IntPtr instance, uint flags);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutPrepareHeader(IntPtr device, IntPtr header, int size);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutWrite(IntPtr device, IntPtr header, int size);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutReset(IntPtr device);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutUnprepareHeader(IntPtr device, IntPtr header, int size);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutClose(IntPtr device);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutGetPosition(IntPtr device, ref MmTime time, int size);
}
