namespace ReaVideoTrim.Timeline;

/// <summary>One clip contributing at a moment, with the source timestamp to show.</summary>
public sealed record ActiveLayer(
    Track Track,
    TimelineClip Clip,
    long SourceTimeUs,
    double Opacity = 1.0,
    double Scale = 1.0,
    double RotationDegrees = 0.0,
    double Volume = 1.0,
    double Pan = 0.0,
    long FadeInDurationUs = 0,
    long FadeOutDurationUs = 0)
{
    public bool ContributesAudio =>
        Clip.Enabled
        && !Track.Muted
        && Track.KindValue == TrackKind.Video; // audio-track clips are handled separately
}

/// <summary>
/// What the timeline shows at one instant. Video layers are ordered bottom to top, so a renderer can
/// composite them in order without re-deriving precedence from track indices.
/// </summary>
public sealed record FrameComposition(
    long AtUs,
    long FrameIndex,
    CanvasSpec Canvas,
    IReadOnlyList<ActiveLayer> VideoLayers,
    IReadOnlyList<ActiveLayer> AudioLayers)
{
    public bool IsGap => VideoLayers.Count == 0;
}

/// <summary>
/// A run of frames during which the active set does not change. Rendering works segment by segment,
/// so every cut lands on a frame boundary and no layer has to be time-shifted inside a segment.
/// </summary>
public sealed record TimelineSegment(
    long StartUs,
    long EndUs,
    int StartFrame,
    int EndFrame,
    IReadOnlyList<ActiveLayer> VideoLayers,
    IReadOnlyList<ActiveLayer> AudioLayers)
{
    public int FrameCount => EndFrame - StartFrame;

    public bool IsGap => VideoLayers.Count == 0;
}

/// <summary>
/// Evaluates a validated project at a timeline position and enumerates its segments.
///
/// All boundary arithmetic is integer: a frame index is floor(us * fpsNum / (fpsDen * 1e6)) and a
/// frame's start timestamp is floor(frame * fpsDen * 1e6 / fpsNum), computed in 128-bit integers so a
/// long timeline cannot overflow. There is no accumulated float error to explain away at a cut.
///
/// Frame ownership rule: a frame belongs to a clip when the clip is active at that frame's start
/// timestamp. A clip that begins mid-frame therefore starts on the next frame, which is the same rule
/// an ffmpeg trim by frame count applies.
/// </summary>
public static class SequenceEvaluator
{
    private const long MicrosecondsPerSecond = 1_000_000;

    /// <summary>Frame index containing <paramref name="atUs"/> (floor).</summary>
    public static long FrameIndexAt(long atUs, CanvasSpec canvas)
    {
        if (canvas.FpsNum <= 0 || canvas.FpsDen <= 0)
        {
            return 0;
        }

        if (atUs <= 0)
        {
            return 0;
        }

        return (long)((Int128)atUs * canvas.FpsNum / ((Int128)canvas.FpsDen * MicrosecondsPerSecond));
    }

    /// <summary>Start timestamp of a frame (floor to the microsecond).</summary>
    public static long FrameStartUs(long frameIndex, CanvasSpec canvas)
    {
        if (canvas.FpsNum <= 0 || canvas.FpsDen <= 0 || frameIndex <= 0)
        {
            return 0;
        }

        return (long)((Int128)frameIndex * canvas.FpsDen * MicrosecondsPerSecond / canvas.FpsNum);
    }

    /// <summary>Smallest frame whose start is at or after <paramref name="atUs"/> (ceiling).</summary>
    public static long FrameCeilingAt(long atUs, CanvasSpec canvas)
    {
        if (canvas.FpsNum <= 0 || canvas.FpsDen <= 0)
        {
            return 0;
        }

        if (atUs <= 0)
        {
            return 0;
        }

        var numerator = (Int128)atUs * canvas.FpsNum;
        var denominator = (Int128)canvas.FpsDen * MicrosecondsPerSecond;
        return (long)((numerator + denominator - 1) / denominator);
    }

    /// <summary>
    /// Number of whole frames in the sequence. Rounding policy: floor, so the export never includes a
    /// frame that the timeline does not fully cover. A 9.5 s timeline at 30 fps is exactly 285 frames.
    /// </summary>
    public static long TotalFrames(ProjectFile project) => FrameIndexAt(project.DurationUs, project.Canvas);

    /// <summary>Duration of the rendered output: whole frames only.</summary>
    public static long RenderedDurationUs(ProjectFile project) =>
        FrameStartUs(TotalFrames(project), project.Canvas);

    public static bool IsVisible(Track track, TimelineClip clip) =>
        clip.Enabled && !track.Hidden && track.KindValue == TrackKind.Video;

    public static bool IsAudible(Track track, TimelineClip clip, MediaAsset? asset) =>
        clip.Enabled && !track.Muted && asset is { HasAudio: true };

    private static bool Covers(TimelineClip clip, long atUs) =>
        atUs >= clip.TimelineStartUs && atUs < clip.TimelineEndUs;

    /// <summary>The composition at a timestamp, with layers bottom to top.</summary>
    public static FrameComposition Evaluate(ProjectFile project, long atUs)
    {
        var canvas = project.Canvas;
        var video = new List<ActiveLayer>();
        var audio = new List<ActiveLayer>();
        var assets = project.Assets.ToDictionary(a => a.Id, StringComparer.Ordinal);

        foreach (var track in project.Tracks.OrderBy(t => t.Index))
        {
            foreach (var clip in track.Clips)
            {
                if (!Covers(clip, atUs))
                {
                    continue;
                }

                var sourceUs = clip.SourceInUs + clip.TimelineOffsetToSourceUs(atUs - clip.TimelineStartUs);
                assets.TryGetValue(clip.AssetId, out var asset);

                if (IsVisible(track, clip))
                {
                    video.Add(new ActiveLayer(track, clip, sourceUs, clip.Opacity, clip.Scale, clip.RotationDegrees,
                        clip.Volume, clip.Pan, clip.FadeInDurationUs, clip.FadeOutDurationUs));
                }

                if (IsAudible(track, clip, asset))
                {
                    audio.Add(new ActiveLayer(track, clip, sourceUs, Volume: clip.Volume, Pan: clip.Pan,
                        FadeInDurationUs: clip.FadeInDurationUs, FadeOutDurationUs: clip.FadeOutDurationUs));
                }
            }
        }

        return new FrameComposition(atUs, FrameIndexAt(atUs, canvas), canvas, video, audio);
    }

    /// <summary>
    /// Splits the sequence into runs of constant composition. Boundaries are frame indices computed
    /// from clip edges, so a segment always covers a whole number of frames and concat order alone
    /// places it in time.
    /// </summary>
    public static List<TimelineSegment> Segments(ProjectFile project)
    {
        var canvas = project.Canvas;
        var totalFrames = TotalFrames(project);
        var segments = new List<TimelineSegment>();

        if (totalFrames <= 0 || project.Tracks.Count == 0)
        {
            return segments;
        }

        var boundaries = new SortedSet<long> { 0, totalFrames };
        foreach (var clip in project.AllClips)
        {
            var start = FrameCeilingAt(clip.TimelineStartUs, canvas);
            var end = FrameCeilingAt(clip.TimelineEndUs, canvas);
            if (start > 0 && start < totalFrames)
            {
                boundaries.Add(start);
            }

            if (end > 0 && end < totalFrames)
            {
                boundaries.Add(end);
            }
        }

        var points = boundaries.ToList();
        for (var i = 0; i < points.Count - 1; i++)
        {
            var startFrame = (int)points[i];
            var endFrame = (int)points[i + 1];
            if (endFrame <= startFrame)
            {
                continue;
            }

            // The composition of the run is the composition at its first frame: by construction it
            // cannot change until the next boundary.
            var startUs = FrameStartUs(startFrame, canvas);
            var composition = Evaluate(project, startUs);

            var previous = segments.Count > 0 ? segments[^1] : null;
            if (previous is not null && SameComposition(previous, composition))
            {
                // A boundary can come from a clip that does not contribute (hidden or muted). Merging
                // keeps the render graph - and therefore the command line - free of no-op segments.
                segments[^1] = new TimelineSegment(previous.StartUs, FrameStartUs(endFrame, canvas),
                    previous.StartFrame, endFrame, previous.VideoLayers, previous.AudioLayers);
                continue;
            }

            segments.Add(new TimelineSegment(
                startUs,
                FrameStartUs(endFrame, canvas),
                startFrame,
                endFrame,
                composition.VideoLayers,
                composition.AudioLayers));
        }

        return segments;
    }

    private static bool SameComposition(TimelineSegment segment, FrameComposition composition)
    {
        if (segment.VideoLayers.Count != composition.VideoLayers.Count
            || segment.AudioLayers.Count != composition.AudioLayers.Count)
        {
            return false;
        }

        for (var i = 0; i < segment.VideoLayers.Count; i++)
        {
            if (!string.Equals(segment.VideoLayers[i].Clip.Id, composition.VideoLayers[i].Clip.Id, StringComparison.Ordinal))
            {
                return false;
            }
        }

        for (var i = 0; i < segment.AudioLayers.Count; i++)
        {
            if (!string.Equals(segment.AudioLayers[i].Clip.Id, composition.AudioLayers[i].Clip.Id, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Assets the timeline needs but cannot read, with the reason.</summary>
    public static List<ValidationIssue> MissingMedia(ProjectFile project)
    {
        var issues = new List<ValidationIssue>();
        foreach (var asset in project.Assets)
        {
            asset.RefreshAvailability();
            if (asset.Availability == MediaAvailability.Missing)
            {
                issues.Add(new ValidationIssue(ValidationSeverity.Error, "media_missing",
                    $"asset '{asset.Id}' ({asset.FileName}) is not available: {asset.AvailabilityDetail}",
                    AssetId: asset.Id));
            }
        }

        return issues;
    }

    /// <summary>Assets whose file exists but no longer matches the recorded size.</summary>
    public static List<ValidationIssue> ChangedMedia(ProjectFile project)
    {
        var issues = new List<ValidationIssue>();
        foreach (var asset in project.Assets)
        {
            asset.RefreshAvailability();
            if (asset.Availability == MediaAvailability.Changed)
            {
                issues.Add(new ValidationIssue(ValidationSeverity.Warning, "media_changed",
                    $"asset '{asset.Id}' ({asset.FileName}): {asset.AvailabilityDetail}",
                    AssetId: asset.Id));
            }
        }

        return issues;
    }
}
