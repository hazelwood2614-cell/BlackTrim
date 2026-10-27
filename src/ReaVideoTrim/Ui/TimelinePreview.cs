using System.Drawing;
using ReaVideoTrim.Timeline;

namespace ReaVideoTrim.Ui;

/// <summary>
/// Frames for the workspace monitor.
///
/// Seeking decodes straight from the topmost visible clip at the playhead, so scrubbing is one ffmpeg
/// call rather than a whole-timeline render. Gaps and empty stretches come back as null, which the
/// monitor draws as black - the same thing the exporter produces for a gap.
///
/// Deliberate limit, stated rather than hidden: with layered tracks this shows the top layer only.
/// The exporter composites every layer (Milestone B), and the preview window from Milestone B renders
/// the true composite through the same graph; this monitor is the fast scrubbing view.
/// </summary>
public sealed class TimelinePreview : IDisposable
{
    private readonly Dictionary<string, MediaInfo> _probe = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    /// <summary>The clip the monitor is currently showing, for the overlay text.</summary>
    public string Describe(ProjectFile project, long atUs)
    {
        var composition = SequenceEvaluator.Evaluate(project, atUs);
        if (composition.VideoLayers.Count == 0)
        {
            return "gap - black";
        }

        var top = composition.VideoLayers[^1];
        var layers = composition.VideoLayers.Count > 1 ? $" (+{composition.VideoLayers.Count - 1} below)" : string.Empty;
        return $"{top.Clip.Name} | layer {top.Track.Index}{layers}";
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

    /// <summary>
    /// One frame at a timeline position, decoded from the top visible layer, or null for a gap.
    /// Safe to call from a worker thread; the caller owns the returned bitmap.
    /// </summary>
    public Bitmap? FrameAt(ProjectFile project, long atUs)
    {
        var composition = SequenceEvaluator.Evaluate(project, atUs);
        if (composition.VideoLayers.Count == 0)
        {
            return null;
        }

        var layer = composition.VideoLayers[^1];
        var asset = project.FindAsset(layer.Clip.AssetId);
        if (asset is null)
        {
            return null;
        }

        var info = InfoFor(asset);
        if (info is null)
        {
            return null;
        }

        return FrameSource.GrabFrame(info, TimelineMath.ToSeconds(layer.SourceTimeUs));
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
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _probe.Clear();
        }
    }
}
