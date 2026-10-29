using System.Diagnostics;

namespace ReaVideoTrim.Rendering;

/// <summary>
/// Where one preview frame's time went.
///
/// The preview is a chain of separate processes and copies - one ffmpeg decode per layer, a raw BGRA
/// buffer, a GDI+ bitmap, a canvas bitmap, then a paint - so "the preview is slow" is not a finding.
/// Each stage is timed where it actually happens, and the numbers are what decides which one to change.
///
/// The decode is split further than "ffmpeg took 90 ms", because the parts have different fixes:
/// <see cref="SpawnMs"/> is process creation (a per-frame cost that only a persistent decoder removes),
/// <see cref="FirstFrameMs"/> is startup + seek + decode + scale of the first frame (what a lower
/// preview resolution or a closer keyframe reduces), and <see cref="PipeMs"/> is moving the raw pixels
/// (what a smaller output size reduces).
/// </summary>
public sealed class FrameStages
{
    /// <summary>Process creation only: <c>Process.Start</c> returning to us.</summary>
    public double SpawnMs { get; set; }

    /// <summary>Process start to the first byte of pixels: ffmpeg start-up, seek, decode and scaling.</summary>
    public double FirstFrameMs { get; set; }

    /// <summary>First byte to the last: the raw BGRA frame crossing the pipe.</summary>
    public double PipeMs { get; set; }

    /// <summary>Raw BGRA to a GDI+ bitmap: the colour/layout conversion, plus one full copy.</summary>
    public double ConvertMs { get; set; }

    /// <summary>Evaluating the sequence at the playhead, before any decode.</summary>
    public double EvaluateMs { get; set; }

    /// <summary>Looking a layer up in the decoded-frame cache.</summary>
    public double CacheLookupMs { get; set; }

    /// <summary>Keeping the decoded frames: the cache clone. Counted separately because it is a copy.</summary>
    public double CacheStoreMs { get; set; }

    /// <summary>
    /// Wall time the layer decodes took. Compared with <see cref="DecodeSumMs"/> it shows how much of
    /// the per-layer work ran in parallel.
    /// </summary>
    public double DecodeWallMs { get; set; }

    /// <summary>Blending the decoded layers onto the canvas bitmap.</summary>
    public double CompositeMs { get; set; }

    /// <summary>Whole call, from entry to the returned frame.</summary>
    public double TotalMs { get; set; }

    /// <summary>Visible layers at this position.</summary>
    public int Layers { get; set; }

    public int CacheHits { get; set; }

    public int CacheMisses { get; set; }

    /// <summary>
    /// Per-layer decode totals. A two-layer frame decodes its layers in parallel, so
    /// <see cref="DecodeSumMs"/> can exceed the wall time the decode took; the gap between them is
    /// the parallelism actually achieved.
    /// </summary>
    public List<FrameStages> LayersDecoded { get; } = new();

    public double DecodeSumMs => LayersDecoded.Sum(l => l.SpawnMs + l.FirstFrameMs + l.PipeMs + l.ConvertMs);

    public FrameStages NewLayer()
    {
        var stage = new FrameStages();
        LayersDecoded.Add(stage);
        return stage;
    }

    public void Reset()
    {
        SpawnMs = FirstFrameMs = PipeMs = ConvertMs = EvaluateMs = CacheLookupMs = 0;
        CacheStoreMs = CompositeMs = DecodeWallMs = TotalMs = 0;
        Layers = CacheHits = CacheMisses = 0;
        LayersDecoded.Clear();
    }

    /// <summary>Starts a stopwatch, for the caller to read elapsed milliseconds from when done.</summary>
    public static double MsSince(long startTimestamp) =>
        (Stopwatch.GetTimestamp() - startTimestamp) * 1000.0 / Stopwatch.Frequency;

    public static long Now() => Stopwatch.GetTimestamp();
}
