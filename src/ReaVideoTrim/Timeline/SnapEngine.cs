namespace ReaVideoTrim.Timeline;

public enum SnapTargetKind
{
    Playhead = 0,
    ClipStart = 1,
    ClipEnd = 2,
    SequenceStart = 3,
    SequenceEnd = 4,
}

/// <summary>One edge a dragged position can latch onto.</summary>
public sealed record SnapCandidate(long Us, SnapTargetKind Kind, string? ClipId = null, int TrackIndex = 0)
{
    public string Describe() => Kind switch
    {
        SnapTargetKind.Playhead => "playhead",
        SnapTargetKind.SequenceStart => "sequence start",
        SnapTargetKind.SequenceEnd => "sequence end",
        SnapTargetKind.ClipStart => $"start of '{ClipId}' (layer {TrackIndex})",
        SnapTargetKind.ClipEnd => $"end of '{ClipId}' (layer {TrackIndex})",
        _ => Kind.ToString(),
    };
}

public sealed record SnapResult(long Us, bool Snapped, SnapCandidate? Target, long DeltaUs, long ToleranceUs)
{
    public string Describe() => Snapped && Target is not null
        ? $"snapped to {Target.Describe()} at {Us} us (moved {DeltaUs} us)"
        : $"free at {Us} us (nearest target beyond {ToleranceUs} us)";
}

/// <summary>
/// Snapping is expressed in screen pixels and converted through the active zoom, so the gesture feels
/// the same whether the timeline shows ten seconds or ten minutes. The choice among equally close
/// targets is a fixed total order, not "whichever the loop saw first", so the same drag always lands
/// on the same microsecond.
/// </summary>
public static class SnapEngine
{
    /// <summary>
    /// Every edge that could pull a position on <paramref name="trackIndex"/>: clip edges on that
    /// track and on the layers directly above and below it. Far-away tracks do not attract, because
    /// an edge four layers up is rarely what the user is aligning to.
    /// </summary>
    public static List<SnapCandidate> Collect(ProjectFile project, int trackIndex, string? excludeClipId = null, long? playheadUs = null)
    {
        var candidates = new List<SnapCandidate>
        {
            new(0, SnapTargetKind.SequenceStart),
        };

        var sequenceEnd = project.DurationUs;
        if (sequenceEnd > 0)
        {
            candidates.Add(new SnapCandidate(sequenceEnd, SnapTargetKind.SequenceEnd));
        }

        if (playheadUs is not null)
        {
            candidates.Add(new SnapCandidate(Math.Max(0, playheadUs.Value), SnapTargetKind.Playhead));
        }

        foreach (var track in project.Tracks)
        {
            if (Math.Abs(track.Index - trackIndex) > 1)
            {
                continue;
            }

            foreach (var clip in track.Clips)
            {
                if (excludeClipId is not null && string.Equals(clip.Id, excludeClipId, StringComparison.Ordinal))
                {
                    continue;
                }

                candidates.Add(new SnapCandidate(clip.TimelineStartUs, SnapTargetKind.ClipStart, clip.Id, track.Index));
                candidates.Add(new SnapCandidate(clip.TimelineEndUs, SnapTargetKind.ClipEnd, clip.Id, track.Index));
            }
        }

        return candidates;
    }

    /// <summary>
    /// Collects visible timeline landmarks for a playhead scrub. Unlike a clip drag, a scrub has no
    /// owning track, so every clip edge is relevant. The current playhead is deliberately excluded:
    /// including it would make the playhead latch to its old position while the user drags away.
    /// </summary>
    public static List<SnapCandidate> CollectForScrub(ProjectFile project)
    {
        var candidates = new List<SnapCandidate>
        {
            new(0, SnapTargetKind.SequenceStart),
        };

        if (project.DurationUs > 0)
        {
            candidates.Add(new SnapCandidate(project.DurationUs, SnapTargetKind.SequenceEnd));
        }

        foreach (var track in project.Tracks)
        {
            foreach (var clip in track.Clips)
            {
                candidates.Add(new SnapCandidate(clip.TimelineStartUs, SnapTargetKind.ClipStart, clip.Id, track.Index));
                candidates.Add(new SnapCandidate(clip.TimelineEndUs, SnapTargetKind.ClipEnd, clip.Id, track.Index));
            }
        }

        return candidates;
    }

    /// <summary>
    /// Snaps <paramref name="valueUs"/> to the nearest candidate within the pixel tolerance.
    /// Ordering when several targets are in range: smaller pixel distance, then smaller microsecond
    /// distance, then the lower timeline position, then kind priority (playhead, clip start, clip
    /// end, sequence start, sequence end), then clip id - a total order, so it is deterministic.
    /// </summary>
    public static SnapResult Snap(
        long valueUs,
        IEnumerable<SnapCandidate> candidates,
        double pixelsPerSecond,
        int tolerancePixels = TimelineMath.DefaultSnapTolerancePixels)
    {
        var pps = TimelineMath.ClampPixelsPerSecond(pixelsPerSecond);
        var toleranceUs = Math.Max(1, (long)Math.Round(tolerancePixels / pps * TimelineMath.MicrosecondsPerSecond,
            MidpointRounding.AwayFromZero));

        SnapCandidate? best = null;
        long bestDelta = long.MaxValue;
        double bestPixelDelta = double.MaxValue;

        foreach (var candidate in candidates)
        {
            var delta = candidate.Us - valueUs;
            var magnitude = Math.Abs(delta);
            if (magnitude > toleranceUs)
            {
                continue;
            }

            var pixelDelta = magnitude / (double)TimelineMath.MicrosecondsPerSecond * pps;

            if (best is null || IsBetter(candidate, pixelDelta, magnitude, best, bestPixelDelta, bestDelta))
            {
                best = candidate;
                bestDelta = magnitude;
                bestPixelDelta = pixelDelta;
            }
        }

        return best is null
            ? new SnapResult(valueUs, false, null, 0, toleranceUs)
            : new SnapResult(best.Us, true, best, best.Us - valueUs, toleranceUs);
    }

    private static bool IsBetter(
        SnapCandidate candidate, double pixelDelta, long magnitude,
        SnapCandidate best, double bestPixelDelta, long bestMagnitude)
    {
        if (pixelDelta < bestPixelDelta - 1e-9)
        {
            return true;
        }

        if (pixelDelta > bestPixelDelta + 1e-9)
        {
            return false;
        }

        if (magnitude != bestMagnitude)
        {
            return magnitude < bestMagnitude;
        }

        if (candidate.Us != best.Us)
        {
            return candidate.Us < best.Us;
        }

        if (candidate.Kind != best.Kind)
        {
            return candidate.Kind < best.Kind;
        }

        return string.CompareOrdinal(candidate.ClipId ?? string.Empty, best.ClipId ?? string.Empty) < 0;
    }
}
