namespace ReaVideoTrim.Timeline;

/// <summary>An edit that was refused, with a code a test or the UI can branch on.</summary>
public sealed record EditError(string Code, string Message, string? ClipId = null, string? TrackId = null);

public sealed class EditResult
{
    public bool Ok { get; private init; }

    /// <summary>The edited project. Null when the edit was refused - nothing partially applied.</summary>
    public ProjectFile? Project { get; private init; }

    public EditError? Error { get; private init; }

    /// <summary>Id of a clip the operation created (split), so a caller can select it.</summary>
    public string? CreatedClipId { get; private init; }

    /// <summary>Every tail created by an atomic multi-clip split, in stable source order.</summary>
    public IReadOnlyList<string> CreatedClipIds { get; private init; } = Array.Empty<string>();

    public static EditResult Success(ProjectFile project, string? createdClipId = null,
        IReadOnlyList<string>? createdClipIds = null) =>
        new()
        {
            Ok = true,
            Project = project,
            CreatedClipId = createdClipId,
            CreatedClipIds = createdClipIds ?? (createdClipId is null ? Array.Empty<string>() : new[] { createdClipId }),
        };

    public static EditResult Fail(string code, string message, string? clipId = null, string? trackId = null) =>
        new() { Ok = false, Error = new EditError(code, message, clipId, trackId) };
}

/// <summary>
/// The editing engine. It owns every rule about where a clip may go, how a trim moves material, and
/// what a split produces; it knows nothing about windows, ffmpeg or media decoding, so it can be
/// exercised in microseconds.
///
/// Atomicity is structural: each operation clones the project, mutates the clone, validates the
/// whole document and returns either the clone or an error. The caller's instance is never touched,
/// so a refused edit cannot leave half a change behind.
/// </summary>
public static class TimelineEditor
{
    public static long TimelineDurationUs(ProjectFile project) => project.DurationUs;

    // ------------------------------------------------------------------ tracks

    public static EditResult AddTrack(ProjectFile project, Track track)
    {
        if (string.IsNullOrWhiteSpace(track.Id))
        {
            return EditResult.Fail("invalid_value", "the track needs a non-empty id", trackId: track.Id);
        }

        var kind = (track.Kind ?? string.Empty).Trim().ToLowerInvariant();
        if (kind != "video" && kind != "audio")
        {
            return EditResult.Fail("invalid_track_kind", $"'{track.Kind}' is not a track kind; use \"video\" or \"audio\"", trackId: track.Id);
        }

        var next = project.Clone();
        if (next.FindTrack(track.Id) is not null)
        {
            return EditResult.Fail("duplicate_track_id", $"a track with id '{track.Id}' already exists", trackId: track.Id);
        }

        var index = Math.Clamp(track.Index, 0, next.Tracks.Count);
        next.Tracks.Add(new Track
        {
            Id = track.Id,
            Name = string.IsNullOrWhiteSpace(track.Name) ? $"Track {next.Tracks.Count + 1}" : track.Name,
            Kind = kind,
            Index = index,
            Muted = track.Muted,
            Hidden = track.Hidden,
            Locked = track.Locked,
            Clips = track.Clips.Select(c => c.Copy()).ToList(),
        });

        return Validate(next.Normalized());
    }

    public static EditResult RemoveTrack(ProjectFile project, string trackId)
    {
        var next = project.Clone();
        var track = next.FindTrack(trackId);
        if (track is null)
        {
            return EditResult.Fail("track_not_found", $"no track with id '{trackId}'", trackId: trackId);
        }

        if (track.Clips.Count > 0)
        {
            return EditResult.Fail("track_not_empty",
                $"track '{track.Name}' still holds {track.Clips.Count} clip(s); remove or move them first", trackId: trackId);
        }

        next.Tracks.Remove(track);
        return Validate(next.Normalized());
    }

    public static EditResult ReorderTrack(ProjectFile project, string trackId, int newIndex)
    {
        var next = project.Clone();
        var track = next.FindTrack(trackId);
        if (track is null)
        {
            return EditResult.Fail("track_not_found", $"no track with id '{trackId}'", trackId: trackId);
        }

        if (newIndex < 0 || newIndex >= next.Tracks.Count)
        {
            return EditResult.Fail("invalid_value",
                $"new layer {newIndex} is outside 0..{Math.Max(0, next.Tracks.Count - 1)}", trackId: trackId);
        }

        // Rebuild the layer order explicitly: Normalize sorts by index, which would undo a move that
        // only rearranges the list.
        var ordered = next.Tracks.OrderBy(t => t.Index).ToList();
        ordered.RemoveAll(t => string.Equals(t.Id, track.Id, StringComparison.Ordinal));
        ordered.Insert(newIndex, track);

        next.Tracks.Clear();
        for (var i = 0; i < ordered.Count; i++)
        {
            var t = ordered[i];
            next.Tracks.Add(new Track
            {
                Id = t.Id,
                Name = t.Name,
                Kind = t.Kind,
                Index = i,
                Muted = t.Muted,
                Hidden = t.Hidden,
                Locked = t.Locked,
                Clips = t.Clips,
            });
        }

        return Validate(next);
    }

    public static EditResult SetTrackFlags(ProjectFile project, string trackId, bool? muted = null, bool? hidden = null, bool? locked = null)
    {
        var next = project.Clone();
        var existing = next.FindTrack(trackId);
        if (existing is null)
        {
            return EditResult.Fail("track_not_found", $"no track with id '{trackId}'", trackId: trackId);
        }

        var index = next.Tracks.IndexOf(existing);
        next.Tracks[index] = new Track
        {
            Id = existing.Id,
            Name = existing.Name,
            Kind = existing.Kind,
            Index = existing.Index,
            Muted = muted ?? existing.Muted,
            Hidden = hidden ?? existing.Hidden,
            Locked = locked ?? existing.Locked,
            Clips = existing.Clips,
        };

        return Validate(next);
    }

    // ------------------------------------------------------------------ media

    /// <summary>
    /// Registers an imported file in the document. Kept here rather than in the window so the
    /// duplicate-id rule and the validation step are the same ones every other edit goes through.
    /// </summary>
    public static EditResult AddAsset(ProjectFile project, MediaAsset asset)
    {
        if (string.IsNullOrWhiteSpace(asset.Id))
        {
            return EditResult.Fail("invalid_value", "the asset needs a non-empty id");
        }

        var next = project.Clone();
        if (next.FindAsset(asset.Id) is not null)
        {
            return EditResult.Fail("duplicate_asset_id", $"an asset with id '{asset.Id}' already exists");
        }

        if (string.IsNullOrWhiteSpace(asset.Path))
        {
            return EditResult.Fail("missing_asset_path", $"asset '{asset.Id}' has no path");
        }

        if (asset.DurationUs <= 0)
        {
            return EditResult.Fail("invalid_asset_duration", $"asset '{asset.Id}' has duration {asset.DurationUs} us");
        }

        next.Assets.Add(asset.Clone());
        return Validate(next);
    }

    // ------------------------------------------------------------------ clips

    public static EditResult AddClip(ProjectFile project, TimelineClip clip)
    {
        var next = project.Clone();

        if (string.IsNullOrWhiteSpace(clip.Id))
        {
            return EditResult.Fail("invalid_value", "the clip needs a non-empty id");
        }

        if (next.FindClip(clip.Id) is not null)
        {
            return EditResult.Fail("duplicate_clip_id", $"a clip with id '{clip.Id}' already exists", clipId: clip.Id);
        }

        var track = next.FindTrack(clip.TrackId);
        if (track is null)
        {
            return EditResult.Fail("track_not_found", $"no track with id '{clip.TrackId}'", clipId: clip.Id, trackId: clip.TrackId);
        }

        var asset = next.FindAsset(clip.AssetId);
        if (asset is null)
        {
            return EditResult.Fail("unknown_asset", $"no asset with id '{clip.AssetId}'", clipId: clip.Id);
        }

        if (clip.TimelineStartUs < 0)
        {
            return EditResult.Fail("negative_timeline_start", $"clip start {clip.TimelineStartUs} us is negative", clipId: clip.Id);
        }

        if (clip.SourceDurationUs <= 0)
        {
            return EditResult.Fail("zero_duration", $"clip duration {clip.SourceDurationUs} us must be positive", clipId: clip.Id);
        }

        if (clip.SourceInUs < 0 || clip.SourceOutUs > asset.DurationUs)
        {
            return EditResult.Fail("invalid_source_range",
                $"clip uses source {clip.SourceInUs}..{clip.SourceOutUs} us but the asset is 0..{asset.DurationUs} us", clipId: clip.Id);
        }

        track.Clips.Add(clip.Copy());
        track.Clips.Sort(ByStartThenId);
        return Validate(next);
    }

    public static EditResult MoveClip(ProjectFile project, string clipId, long timelineStartUs)
    {
        var next = project.Clone();
        var found = next.FindClip(clipId);
        if (found is null)
        {
            return EditResult.Fail("clip_not_found", $"no clip with id '{clipId}'", clipId: clipId);
        }

        if (timelineStartUs < 0)
        {
            return EditResult.Fail("negative_timeline_start", $"clip start {timelineStartUs} us is negative", clipId: clipId);
        }

        var (track, clip) = found.Value;
        var index = track.Clips.IndexOf(clip);
        track.Clips[index] = clip with { TimelineStartUs = timelineStartUs };
        track.Clips.Sort(ByStartThenId);
        return Validate(next);
    }

    /// <summary>
    /// Atomically translates a group of clips. Every clip receives the same timeline delta and every
    /// source track receives the same layer delta, preserving all relative timing and track offsets.
    /// The candidate is validated only after the whole group is placed, so selected clips never
    /// collide with one another merely because they are processed in a particular order.
    /// </summary>
    public static EditResult MoveClips(ProjectFile project, IEnumerable<string> clipIds, long timelineDeltaUs,
        int trackIndexDelta = 0)
    {
        var ids = clipIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0)
        {
            return EditResult.Fail("empty_selection", "select at least one clip to move");
        }

        var originals = new List<(Track Track, TimelineClip Clip)>();
        foreach (var id in ids)
        {
            var found = project.FindClip(id);
            if (found is null)
            {
                return EditResult.Fail("clip_not_found", $"no clip with id '{id}'", clipId: id);
            }

            if (found.Value.Track.Locked)
            {
                return EditResult.Fail("track_locked", $"track '{found.Value.Track.Name}' is locked", clipId: id,
                    trackId: found.Value.Track.Id);
            }

            if (found.Value.Clip.TimelineStartUs + timelineDeltaUs < 0)
            {
                return EditResult.Fail("negative_timeline_start", $"moving '{id}' would place it before timeline zero", clipId: id);
            }

            originals.Add(found.Value);
        }

        var orderedTracks = project.Tracks.OrderBy(track => track.Index).ToArray();
        var targetBySource = new Dictionary<string, Track>(StringComparer.Ordinal);
        foreach (var source in originals.Select(item => item.Track).DistinctBy(track => track.Id))
        {
            var targetIndex = source.Index + trackIndexDelta;
            if (targetIndex < 0 || targetIndex >= orderedTracks.Length)
            {
                return EditResult.Fail("track_out_of_range", $"moving '{source.Name}' by {trackIndexDelta} track(s) leaves the timeline",
                    trackId: source.Id);
            }

            var target = orderedTracks[targetIndex];
            if (target.KindValue != source.KindValue)
            {
                return EditResult.Fail("incompatible_track_kind", $"cannot move {source.KindValue.ToString().ToLowerInvariant()} clips onto '{target.Name}'",
                    trackId: target.Id);
            }

            if (target.Locked)
            {
                return EditResult.Fail("track_locked", $"track '{target.Name}' is locked", trackId: target.Id);
            }

            targetBySource[source.Id] = target;
        }

        var next = project.Clone();
        foreach (var id in ids)
        {
            var found = next.FindClip(id)!.Value;
            found.Track.Clips.Remove(found.Clip);
        }

        foreach (var original in originals)
        {
            var targetId = targetBySource[original.Track.Id].Id;
            var target = next.FindTrack(targetId)!;
            target.Clips.Add(original.Clip with
            {
                TrackId = targetId,
                TimelineStartUs = original.Clip.TimelineStartUs + timelineDeltaUs,
            });
        }

        foreach (var track in next.Tracks)
        {
            track.Clips.Sort(ByStartThenId);
        }

        return Validate(next);
    }

    public static EditResult MoveClipToTrack(ProjectFile project, string clipId, string targetTrackId)
    {
        var next = project.Clone();
        var found = next.FindClip(clipId);
        if (found is null)
        {
            return EditResult.Fail("clip_not_found", $"no clip with id '{clipId}'", clipId: clipId);
        }

        var target = next.FindTrack(targetTrackId);
        if (target is null)
        {
            return EditResult.Fail("track_not_found", $"no track with id '{targetTrackId}'", clipId: clipId, trackId: targetTrackId);
        }

        var (source, clip) = found.Value;
        if (string.Equals(source.Id, target.Id, StringComparison.Ordinal))
        {
            return EditResult.Success(next);
        }

        if (source.KindValue != target.KindValue)
        {
            return EditResult.Fail("incompatible_track_kind",
                $"a {source.KindValue.ToString().ToLowerInvariant()} clip cannot live on the {target.KindValue.ToString().ToLowerInvariant()} track '{target.Name}'",
                clipId: clipId, trackId: targetTrackId);
        }

        source.Clips.Remove(clip);
        var moved = clip with { TrackId = target.Id };
        target.Clips.Add(moved);
        target.Clips.Sort(ByStartThenId);
        return Validate(next);
    }

    /// <summary>Applies the visual properties shared by preview and export for one video clip.</summary>
    public static EditResult SetClipTransform(ProjectFile project, string clipId, double scale, double opacity, double rotationDegrees)
    {
        var next = project.Clone();
        var found = next.FindClip(clipId);
        if (found is null)
        {
            return EditResult.Fail("clip_not_found", $"no clip with id '{clipId}'", clipId: clipId);
        }

        var (track, clip) = found.Value;
        if (track.KindValue != TrackKind.Video)
        {
            return EditResult.Fail("incompatible_track_kind", "visual transforms apply to video clips only", clipId: clipId,
                trackId: track.Id);
        }

        if (!double.IsFinite(scale) || scale < 0.1 || scale > 4.0)
        {
            return EditResult.Fail("invalid_clip_scale", "scale must be between 0.1 and 4", clipId: clipId);
        }

        if (!double.IsFinite(opacity) || opacity < 0 || opacity > 1)
        {
            return EditResult.Fail("invalid_clip_opacity", "opacity must be between 0 and 1", clipId: clipId);
        }

        if (!double.IsFinite(rotationDegrees) || rotationDegrees < -180 || rotationDegrees > 180)
        {
            return EditResult.Fail("invalid_clip_rotation", "rotation must be between -180 and 180 degrees", clipId: clipId);
        }

        var index = track.Clips.IndexOf(clip);
        track.Clips[index] = clip with { Scale = scale, Opacity = opacity, RotationDegrees = rotationDegrees };
        return Validate(next);
    }

    /// <summary>
    /// Changes a clip's playback rate without changing its source trim. The resulting timeline span
    /// is validated with every other placement rule, so slowing a clip into its neighbour is refused
    /// atomically instead of leaving an invalid sequence behind.
    /// </summary>
    public static EditResult SetClipSpeed(ProjectFile project, string clipId, double speedRatio)
    {
        if (!double.IsFinite(speedRatio) || speedRatio < TimelineMath.MinSpeedRatio || speedRatio > TimelineMath.MaxSpeedRatio)
        {
            return EditResult.Fail("invalid_clip_speed",
                $"speed must be between {TimelineMath.MinSpeedRatio:0.##}x and {TimelineMath.MaxSpeedRatio:0.##}x", clipId);
        }

        var next = project.Clone();
        var found = next.FindClip(clipId);
        if (found is null)
        {
            return EditResult.Fail("clip_not_found", $"no clip with id '{clipId}'", clipId: clipId);
        }

        var (track, clip) = found.Value;
        var index = track.Clips.IndexOf(clip);
        track.Clips[index] = ClampFades(clip with { SpeedRatio = speedRatio });
        track.Clips.Sort(ByStartThenId);
        return Validate(next);
    }

    /// <summary>
    /// Applies the audio controls for a clip. Fades are timeline-time values and clamp to the
    /// clip's current visible duration, which makes a drag beyond either edge stop gracefully.
    /// </summary>
    public static EditResult SetClipAudio(ProjectFile project, string clipId, double volume, double pan,
        long fadeInDurationUs, long fadeOutDurationUs)
    {
        if (!double.IsFinite(volume) || volume < 0 || volume > 4)
        {
            return EditResult.Fail("invalid_clip_volume", "volume must be between 0 and 4", clipId);
        }

        if (!double.IsFinite(pan) || pan < -1 || pan > 1)
        {
            return EditResult.Fail("invalid_clip_pan", "pan must be between -1 (left) and 1 (right)", clipId);
        }

        var next = project.Clone();
        var found = next.FindClip(clipId);
        if (found is null)
        {
            return EditResult.Fail("clip_not_found", $"no clip with id '{clipId}'", clipId: clipId);
        }

        var (track, clip) = found.Value;
        var duration = clip.TimelineDurationUs;
        var index = track.Clips.IndexOf(clip);
        track.Clips[index] = clip with
        {
            Volume = volume,
            Pan = pan,
            FadeInDurationUs = Math.Clamp(fadeInDurationUs, 0, duration),
            FadeOutDurationUs = Math.Clamp(fadeOutDurationUs, 0, duration),
        };
        return Validate(next);
    }

    /// <summary>
    /// Moves the in-point. The material that stays on screen does not move, so the timeline start
    /// shifts by the same amount: cutting one second off the head means the clip now begins one
    /// second later with one second less. The request is clamped to what the media and the timeline
    /// allow rather than refused, because a trim handle dragged past the end should stop, not error.
    /// </summary>
    public static EditResult TrimClipStart(ProjectFile project, string clipId, long newSourceInUs)
    {
        var next = project.Clone();
        var found = next.FindClip(clipId);
        if (found is null)
        {
            return EditResult.Fail("clip_not_found", $"no clip with id '{clipId}'", clipId: clipId);
        }

        var (track, clip) = found.Value;
        // Keep the clip's timeline end fixed while trimming the head. At non-unit speed the amount
        // removed from the timeline is not the source delta, so derive the new start from its new
        // effective duration rather than assuming one source microsecond equals one timeline one.
        var minimum = MinimumSourceInAtTimelineZero(clip);
        var maximum = clip.SourceOutUs - 1;
        if (maximum < minimum)
        {
            return EditResult.Fail("invalid_source_range",
                $"clip '{clip.Id}' has no room to trim; its range is {clip.SourceInUs}..{clip.SourceOutUs} us", clipId: clipId);
        }

        var clamped = Math.Clamp(newSourceInUs, minimum, maximum);
        var delta = clamped - clip.SourceInUs;
        var newSourceDuration = clip.SourceDurationUs - delta;
        var updated = ClampFades(clip with
        {
            SourceInUs = clamped,
            SourceDurationUs = newSourceDuration,
            TimelineStartUs = clip.TimelineEndUs - TimelineMath.TimelineDurationUs(newSourceDuration, clip.SpeedRatio),
        });

        var index = track.Clips.IndexOf(clip);
        track.Clips[index] = updated;
        track.Clips.Sort(ByStartThenId);
        return Validate(next);
    }

    /// <summary>Moves the out-point only; the clip keeps its place and grows or shrinks to the right.</summary>
    public static EditResult TrimClipEnd(ProjectFile project, string clipId, long newSourceOutUs)
    {
        var next = project.Clone();
        var found = next.FindClip(clipId);
        if (found is null)
        {
            return EditResult.Fail("clip_not_found", $"no clip with id '{clipId}'", clipId: clipId);
        }

        var asset = next.FindAsset(found.Value.Clip.AssetId);
        if (asset is null)
        {
            return EditResult.Fail("unknown_asset", $"clip '{clipId}' references missing asset '{found.Value.Clip.AssetId}'", clipId: clipId);
        }

        var (track, clip) = found.Value;
        var maximum = asset.DurationUs;
        var minimum = clip.SourceInUs + 1;
        if (maximum < minimum)
        {
            return EditResult.Fail("invalid_source_range",
                $"asset is only {asset.DurationUs} us long, leaving no room after the in-point", clipId: clipId);
        }

        var clamped = Math.Clamp(newSourceOutUs, minimum, maximum);
        var index = track.Clips.IndexOf(clip);
        track.Clips[index] = ClampFades(clip with { SourceDurationUs = clamped - clip.SourceInUs });
        return Validate(next);
    }

    /// <summary>
    /// Splits at a timeline position strictly inside the clip. The head keeps the original id; the
    /// tail gets <paramref name="newClipId"/> (or a generated one) and starts where the cut lands, so
    /// concat order and total duration are unchanged.
    /// </summary>
    public static EditResult SplitClip(ProjectFile project, string clipId, long atTimelineUs, string? newClipId = null)
    {
        var next = project.Clone();
        var found = next.FindClip(clipId);
        if (found is null)
        {
            return EditResult.Fail("clip_not_found", $"no clip with id '{clipId}'", clipId: clipId);
        }

        var (track, clip) = found.Value;
        var timelineOffset = atTimelineUs - clip.TimelineStartUs;
        var sourceOffset = clip.TimelineOffsetToSourceUs(timelineOffset);
        if (timelineOffset <= 0 || timelineOffset >= clip.TimelineDurationUs || sourceOffset <= 0 || sourceOffset >= clip.SourceDurationUs)
        {
            return EditResult.Fail("split_outside_clip",
                $"cannot split '{clipId}' at {atTimelineUs} us: the clip covers {clip.TimelineStartUs}..{clip.TimelineEndUs} us",
                clipId: clipId);
        }

        var tailId = string.IsNullOrWhiteSpace(newClipId)
            ? $"clip-{Guid.NewGuid().ToString("N")[..8]}"
            : newClipId;

        if (string.Equals(tailId, clipId, StringComparison.Ordinal) || next.FindClip(tailId) is not null)
        {
            return EditResult.Fail("duplicate_clip_id", $"a clip with id '{tailId}' already exists", clipId: tailId);
        }

        var head = ClampFades(clip with { SourceDurationUs = sourceOffset });
        var tail = ClampFades(clip with
        {
            Id = tailId,
            TimelineStartUs = atTimelineUs,
            SourceInUs = clip.SourceInUs + sourceOffset,
            SourceDurationUs = clip.SourceDurationUs - sourceOffset,
        });

        var index = track.Clips.IndexOf(clip);
        track.Clips[index] = head;
        track.Clips.Add(tail);
        track.Clips.Sort(ByStartThenId);
        return Validate(next, tailId);
    }

    /// <summary>
    /// Splits every requested clip that strictly contains <paramref name="atTimelineUs"/> as one
    /// transaction. When <paramref name="selectedClipIds"/> is empty, all tracks intersecting the
    /// playhead participate. This is intentionally not a loop over <see cref="SplitClip"/>: one
    /// session apply produces one undo entry and no partial split can survive a later refusal.
    /// </summary>
    public static EditResult SplitClipsAt(ProjectFile project, IEnumerable<string>? selectedClipIds, long atTimelineUs)
    {
        atTimelineUs = TimelineMath.SnapToFrameBoundary(atTimelineUs, project.Canvas.FpsNum, project.Canvas.FpsDen);
        var selected = (selectedClipIds ?? Array.Empty<string>())
            .Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray();
        (Track Track, TimelineClip Clip)[] requested;
        if (selected.Length > 0)
        {
            var selectedFound = new List<(Track Track, TimelineClip Clip)>();
            foreach (var id in selected)
            {
                var found = project.FindClip(id);
                if (found is null)
                {
                    return EditResult.Fail("clip_not_found", $"no clip with id '{id}'", clipId: id);
                }

                selectedFound.Add(found.Value);
            }

            requested = selectedFound.ToArray();
        }
        else
        {
            requested = project.Tracks.OrderBy(track => track.Index)
                .SelectMany(track => track.Clips.Select(clip => (track, clip))).ToArray();
        }

        var intersecting = requested
            .Where(item => atTimelineUs > item.Clip.TimelineStartUs && atTimelineUs < item.Clip.TimelineEndUs)
            .OrderBy(item => item.Track.Index).ThenBy(item => item.Clip.TimelineStartUs).ThenBy(item => item.Clip.Id, StringComparer.Ordinal)
            .ToArray();
        if (intersecting.Length == 0)
        {
            return EditResult.Fail("split_outside_clip", $"no requested clip contains {atTimelineUs} us");
        }

        if (intersecting.Any(item => item.Track.Locked))
        {
            var locked = intersecting.First(item => item.Track.Locked);
            return EditResult.Fail("track_locked", $"track '{locked.Track.Name}' is locked", clipId: locked.Clip.Id, trackId: locked.Track.Id);
        }

        var next = project.Clone();
        var created = new List<string>();
        foreach (var original in intersecting)
        {
            var found = next.FindClip(original.Clip.Id)!.Value;
            var sourceOffset = found.Clip.TimelineOffsetToSourceUs(atTimelineUs - found.Clip.TimelineStartUs);
            var tailId = NextSplitId(next, found.Clip.Id);
            var head = ClampFades(found.Clip with { SourceDurationUs = sourceOffset });
            var tail = ClampFades(found.Clip with
            {
                Id = tailId,
                TimelineStartUs = atTimelineUs,
                SourceInUs = found.Clip.SourceInUs + sourceOffset,
                SourceDurationUs = found.Clip.SourceDurationUs - sourceOffset,
            });
            var index = found.Track.Clips.IndexOf(found.Clip);
            found.Track.Clips[index] = head;
            found.Track.Clips.Add(tail);
            created.Add(tailId);
        }

        foreach (var track in next.Tracks)
        {
            track.Clips.Sort(ByStartThenId);
        }

        return Validate(next, created[0], created);
    }

    public static EditResult DeleteClip(ProjectFile project, string clipId)
    {
        var next = project.Clone();
        var found = next.FindClip(clipId);
        if (found is null)
        {
            return EditResult.Fail("clip_not_found", $"no clip with id '{clipId}'", clipId: clipId);
        }

        found.Value.Track.Clips.Remove(found.Value.Clip);
        return Validate(next);
    }

    /// <summary>
    /// Deletes a clip and closes the resulting gap on its track by moving later clips left by the
    /// removed clip's timeline duration. This is deliberately a track-local operation: other
    /// tracks keep their timing, so a ripple delete cannot silently change audio/video sync.
    /// </summary>
    public static EditResult RippleDeleteClip(ProjectFile project, string clipId)
    {
        var next = project.Clone();
        var found = next.FindClip(clipId);
        if (found is null)
        {
            return EditResult.Fail("clip_not_found", $"no clip with id '{clipId}'", clipId: clipId);
        }

        var (track, clip) = found.Value;
        var removedStart = clip.TimelineStartUs;
        var removedDuration = clip.TimelineDurationUs;
        track.Clips.Remove(clip);

        for (var i = 0; i < track.Clips.Count; i++)
        {
            var later = track.Clips[i];
            if (later.TimelineStartUs > removedStart)
            {
                track.Clips[i] = later with
                {
                    TimelineStartUs = Math.Max(0, later.TimelineStartUs - removedDuration),
                };
            }
        }

        track.Clips.Sort(ByStartThenId);
        return Validate(next);
    }

    // ------------------------------------------------------------------ helpers

    private static int ByStartThenId(TimelineClip a, TimelineClip b)
    {
        var byStart = a.TimelineStartUs.CompareTo(b.TimelineStartUs);
        return byStart != 0 ? byStart : string.CompareOrdinal(a.Id, b.Id);
    }

    /// <summary>Earliest source in-point that still keeps a clip's fixed timeline end at or after zero.</summary>
    private static long MinimumSourceInAtTimelineZero(TimelineClip clip)
    {
        var earliest = 0L;
        var latest = clip.SourceInUs;
        while (earliest < latest)
        {
            var candidate = earliest + (latest - earliest) / 2;
            var candidateDuration = clip.SourceOutUs - candidate;
            if (TimelineMath.TimelineDurationUs(candidateDuration, clip.SpeedRatio) <= clip.TimelineEndUs)
            {
                latest = candidate;
            }
            else
            {
                earliest = candidate + 1;
            }
        }

        return earliest;
    }

    private static TimelineClip ClampFades(TimelineClip clip)
    {
        var duration = clip.TimelineDurationUs;
        return clip with
        {
            FadeInDurationUs = Math.Clamp(clip.FadeInDurationUs, 0, duration),
            FadeOutDurationUs = Math.Clamp(clip.FadeOutDurationUs, 0, duration),
        };
    }

    /// <summary>
    /// Runs the full validator. A single failure refuses the edit and reports every reason, which is
    /// what makes "invalid edits fail with actionable errors" true rather than aspirational.
    /// </summary>
    private static string NextSplitId(ProjectFile project, string clipId)
    {
        var number = 1;
        string candidate;
        do
        {
            candidate = $"{clipId}-split-{number++}";
        }
        while (project.FindClip(candidate) is not null);
        return candidate;
    }

    private static EditResult Validate(ProjectFile candidate, string? createdClipId = null,
        IReadOnlyList<string>? createdClipIds = null)
    {
        var issues = ProjectValidator.Validate(candidate);
        var errors = issues.Where(i => i.Severity == ValidationSeverity.Error).ToList();
        if (errors.Count == 0)
        {
            return EditResult.Success(candidate, createdClipId, createdClipIds);
        }

        var first = errors[0];
        var message = string.Join("; ", errors.Select(e => e.Message));
        return EditResult.Fail(first.Code, message, first.ClipId, first.TrackId);
    }
}
