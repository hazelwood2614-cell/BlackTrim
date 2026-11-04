using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using ReaVideoTrim.Rendering;
using ReaVideoTrim.Timeline;

namespace ReaVideoTrim.Ui;

/// <summary>
/// Frames for the workspace monitor.
///
/// A frame is the composite of every visible layer at the playhead, drawn back to front onto a black
/// canvas exactly where <see cref="CompositionLayout"/> says each source belongs. That is the same
/// geometry the export graph is given, so the monitor shows the render's composition rather than the
/// top layer's picture: a portrait clip on V2 shows with the landscape clip beneath it visible either
/// side of it, a hidden track contributes nothing, and black appears only where no layer covers.
///
/// Each layer is one ffmpeg decode at its own source timestamp, so scrubbing stays a small number of
/// short decodes rather than a whole-timeline render.
/// </summary>
public sealed class TimelinePreview : IDisposable
{
    private readonly Dictionary<string, MediaInfo> _probe = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    // Decoded-layer cache. Stepping and scrubbing revisit the same handful of source frames, and each
    // miss is an ffmpeg process; keeping the last few frames makes back-and-forth editing immediate.
    // Playback moves forward continuously, so it mostly misses by design.
    private readonly Dictionary<string, Bitmap> _frameCache = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _frameOrder = new();
    private const int FrameCacheLimit = 48;

    /// <summary>Layers the last composite could not decode, for the overlay text. Empty when clean.</summary>
    public IReadOnlyList<string> LastFailedLayers { get; private set; } = Array.Empty<string>();

    /// <summary>The clip the monitor is currently showing, for the overlay text.</summary>
    public string Describe(ProjectFile project, long atUs)
    {
        var composition = SequenceEvaluator.Evaluate(project, atUs);
        return DescribeComposition(project, composition);
    }

    public string DescribeComposition(ProjectFile project, FrameComposition composition)
    {
        if (composition.VideoLayers.Count == 0)
        {
            return "gap - black";
        }

        var top = composition.VideoLayers[^1];
        var parts = new List<string> { $"{top.Clip.Name} | layer {top.Track.Index}" };
        if (composition.VideoLayers.Count > 1)
        {
            parts.Add($"+{composition.VideoLayers.Count - 1} below");
        }

        var hidden = project.Tracks.Count(t => t.Hidden);
        var muted = project.Tracks.Count(t => t.Muted);
        if (hidden > 0)
        {
            parts.Add($"{hidden} hidden");
        }

        if (muted > 0)
        {
            parts.Add($"{muted} muted");
        }

        return string.Join(" | ", parts);
    }

    public MediaInfo? InfoFor(MediaAsset asset)
    {
        lock (_gate)
        {
            if (_probe.TryGetValue(asset.Path, out var cached))
            {
                return cached;
            }
        }

        try
        {
            var info = MediaProbe.Inspect(asset.Path);
            lock (_gate)
            {
                _probe[asset.Path] = info;
                return info;
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>One frame at a timeline position: every visible layer composited, or null for a gap.</summary>
    public Bitmap? FrameAt(ProjectFile project, long atUs, int? maxWidth = null, int? maxHeight = null) =>
        Composite(project, SequenceEvaluator.Evaluate(project, atUs), maxWidth, maxHeight);

    /// <summary>
    /// One frame at a timeline position, reporting its stages. The sequence evaluation is timed too:
    /// it happens on every request and is easy to assume away as free.
    /// </summary>
    public Bitmap? FrameAt(ProjectFile project, long atUs, int? maxWidth, int? maxHeight, FrameStages stages)
    {
        var start = FrameStages.Now();
        var composition = SequenceEvaluator.Evaluate(project, atUs);
        stages.EvaluateMs = FrameStages.MsSince(start);
        return Composite(project, composition, maxWidth, maxHeight, stages);
    }

    /// <summary>
    /// Composites a composition onto a bitmap. Safe to call from a worker thread; the caller owns the
    /// returned bitmap.
    ///
    /// <paramref name="maxWidth"/>/<paramref name="maxHeight"/> bound the output: the monitor composes
    /// at the size it will draw, which is the same composition resized (every rectangle goes through
    /// <see cref="CompositionLayout.Scale"/>) for a fraction of the decode work. Omitting them composes
    /// at canvas resolution, which is what the export comparison uses.
    ///
    /// Layers are decoded in parallel. Each one is an ffmpeg process, so serialising them made a
    /// two-layer frame cost the sum of both decodes instead of the slower of the two - the single
    /// largest cost in interactive scrubbing when this was measured.
    /// </summary>
    public Bitmap? Composite(ProjectFile project, FrameComposition composition, int? maxWidth = null, int? maxHeight = null) =>
        Composite(project, composition, maxWidth, maxHeight, null);

    /// <summary>
    /// The same composite, reporting where its time went. The profiler needs the split - decode versus
    /// cache versus GDI blending - and taking it here means the numbers come from the code the window
    /// runs, not from a re-implementation that could be flattered by the measurement.
    /// </summary>
    public Bitmap? Composite(ProjectFile project, FrameComposition composition, int? maxWidth, int? maxHeight,
        FrameStages? stages)
    {
        var entry = FrameStages.Now();
        var canvas = project.Canvas;
        var canvasWidth = Math.Max(2, canvas.Width);
        var canvasHeight = Math.Max(2, canvas.Height);
        var (width, height) = CompositionLayout.OutputSize(canvasWidth, canvasHeight, maxWidth, maxHeight);
        var failed = new List<string>();

        var pending = new List<(ActiveLayer Layer, MediaInfo Info, LayerPlacement Placement)>();
        foreach (var layer in composition.VideoLayers)
        {
            var asset = project.FindAsset(layer.Clip.AssetId);
            if (asset is null)
            {
                failed.Add(layer.Clip.Name + " (no asset)");
                continue;
            }

            var info = InfoFor(asset);
            if (info is null)
            {
                failed.Add(layer.Clip.Name + " (unreadable)");
                continue;
            }

            // Asset dimensions are what the render graph lays out with, so the monitor uses the same
            // numbers; the probe is only consulted when an older project recorded none.
            var sourceWidth = asset.Width > 0 ? asset.Width : info.Width;
            var sourceHeight = asset.Height > 0 ? asset.Height : info.Height;
            var placement = CompositionLayout.Scale(
                CompositionLayout.Fit(sourceWidth, sourceHeight, canvasWidth, canvasHeight),
                canvasWidth, canvasHeight, width, height);
            pending.Add((layer, info, placement));
        }

        var keys = pending.Select(p => FrameKey(p.Layer, p.Info, p.Placement)).ToArray();
        var decoded = new Bitmap?[pending.Count];
        var misses = new List<int>();
        var lookupStart = FrameStages.Now();
        for (var i = 0; i < pending.Count; i++)
        {
            var cached = TakeCached(keys[i]);
            if (cached is null)
            {
                misses.Add(i);
            }
            else
            {
                decoded[i] = cached;
            }
        }

        if (stages is not null)
        {
            stages.CacheLookupMs = FrameStages.MsSince(lookupStart);
            stages.Layers = pending.Count;
            stages.CacheHits = pending.Count - misses.Count;
            stages.CacheMisses = misses.Count;
        }

        var decodeStart = FrameStages.Now();
        if (misses.Count > 1)
        {
            // Each miss reports into its own record, so a two-layer frame shows both decodes and how
            // much of their cost the parallel run actually overlapped.
            Parallel.ForEach(misses, i =>
            {
                var item = pending[i];
                var layerStages = stages?.NewLayer();
                decoded[i] = FrameSource.GrabFrame(item.Info, TimelineMath.ToSeconds(item.Layer.SourceTimeUs),
                    item.Placement.Width, item.Placement.Height, layerStages);
            });
        }
        else if (misses.Count == 1)
        {
            var i = misses[0];
            var item = pending[i];
            decoded[i] = FrameSource.GrabFrame(item.Info, TimelineMath.ToSeconds(item.Layer.SourceTimeUs),
                item.Placement.Width, item.Placement.Height, stages?.NewLayer());
        }

        var decodeWallMs = FrameStages.MsSince(decodeStart);
        var storeStart = FrameStages.Now();
        for (var i = 0; i < decoded.Length; i++)
        {
            if (decoded[i] is not null)
            {
                Store(keys[i], decoded[i]!);
            }
        }

        if (stages is not null)
        {
            stages.CacheStoreMs = FrameStages.MsSince(storeStart);
        }

        var compositeStart = FrameStages.Now();
        var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        try
        {
            using (var g = Graphics.FromImage(bitmap))
            {
                g.Clear(Color.Black);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingMode = CompositingMode.SourceOver;

                // VideoLayers is ordered bottom to top, so drawing in order is the compositing order.
                for (var i = 0; i < pending.Count; i++)
                {
                    var (layer, _, placement) = pending[i];
                    var frame = decoded[i];
                    if (frame is null)
                    {
                        failed.Add(layer.Clip.Name + " (decode failed)");
                        continue;
                    }

                    // Build the fitted layer on a transparent canvas, then transform that canvas about
                    // its centre. This mirrors the FFmpeg graph: zoom preserves transparent margins,
                    // rotation is clipped to the project canvas, and alpha blends over lower tracks.
                    using var layerCanvas = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                    using (var layerGraphics = Graphics.FromImage(layerCanvas))
                    {
                        layerGraphics.Clear(Color.Transparent);
                        layerGraphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        layerGraphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        layerGraphics.DrawImage(frame, new Rectangle(placement.X, placement.Y, placement.Width, placement.Height));
                    }

                    var state = g.Save();
                    try
                    {
                        var centreX = width / 2f;
                        var centreY = height / 2f;
                        g.TranslateTransform(centreX, centreY);
                        g.RotateTransform((float)layer.RotationDegrees);
                        g.ScaleTransform((float)layer.Scale, (float)layer.Scale);
                        g.TranslateTransform(-centreX, -centreY);

                        using var attributes = new ImageAttributes();
                        attributes.SetColorMatrix(new ColorMatrix
                        {
                            Matrix00 = 1,
                            Matrix11 = 1,
                            Matrix22 = 1,
                            Matrix33 = (float)layer.Opacity,
                            Matrix44 = 1,
                        });
                        g.DrawImage(layerCanvas, new Rectangle(0, 0, width, height), 0, 0, width, height,
                            GraphicsUnit.Pixel, attributes);
                    }
                    finally
                    {
                        g.Restore(state);
                    }
                }
            }
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
        finally
        {
            foreach (var frame in decoded)
            {
                frame?.Dispose();
            }
        }

        if (stages is not null)
        {
            stages.CompositeMs = FrameStages.MsSince(compositeStart);
            stages.DecodeWallMs = decodeWallMs;
            stages.TotalMs = FrameStages.MsSince(entry);
        }

        LastFailedLayers = failed;
        return bitmap;
    }

    /// <summary>Thumbnail for the media bin, scaled to <paramref name="width"/> pixels.</summary>
    public Bitmap? Thumbnail(MediaAsset asset, int width = 160)
    {
        var info = InfoFor(asset);
        if (info is null)
        {
            return null;
        }

        var seconds = Math.Min(Math.Max(0.1, info.Duration * 0.1), Math.Max(0.1, info.Duration - 0.05));
        return FrameSource.GrabFrame(info, seconds, width);
    }

    public void Forget(MediaAsset asset)
    {
        lock (_gate)
        {
            _probe.Remove(asset.Path);
            var prefix = asset.Id + "|";
            foreach (var key in _frameCache.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            {
                if (_frameCache.Remove(key, out var cached))
                {
                    cached.Dispose();
                }

                _frameOrder.Remove(key);
            }
        }
    }

    /// <summary>Identity of one decoded layer frame: asset, source frame, and decoded size.</summary>
    private static string FrameKey(ActiveLayer layer, MediaInfo info, LayerPlacement placement)
    {
        var fps = info.FrameRate > 0.001 ? info.FrameRate : 30.0;
        var frame = (long)Math.Floor(TimelineMath.ToSeconds(layer.SourceTimeUs) * fps + 1e-6);
        return $"{layer.Clip.AssetId}|{frame}|{placement.Width}x{placement.Height}";
    }

    /// <summary>A copy of a cached frame: the cache owns its bitmaps, the caller owns what it is given.</summary>
    private Bitmap? TakeCached(string key)
    {
        lock (_gate)
        {
            if (!_frameCache.TryGetValue(key, out var cached))
            {
                return null;
            }

            _frameOrder.Remove(key);
            _frameOrder.AddFirst(key);
            return (Bitmap)cached.Clone();
        }
    }

    private void Store(string key, Bitmap frame)
    {
        lock (_gate)
        {
            if (_frameCache.ContainsKey(key))
            {
                return;
            }

            _frameCache[key] = (Bitmap)frame.Clone();
            _frameOrder.AddFirst(key);
            while (_frameOrder.Count > FrameCacheLimit && _frameOrder.Last is { } last)
            {
                _frameOrder.RemoveLast();
                if (_frameCache.Remove(last.Value, out var old))
                {
                    old.Dispose();
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _probe.Clear();
            foreach (var cached in _frameCache.Values)
            {
                cached.Dispose();
            }

            _frameCache.Clear();
            _frameOrder.Clear();
        }
    }
}
