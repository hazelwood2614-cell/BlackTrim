using System.Text.Json;

namespace ReaVideoTrim.Timeline;

/// <summary>
/// Builds the Milestone A sample: two tracks, three clips, one deliberate gap, all times in whole
/// microseconds. It exists so the format and the editor have a concrete, inspectable example that is
/// produced by the same code the app uses - not hand-written JSON that could drift from the schema.
/// </summary>
public static class ProjectSample
{
    public const long MinimumSourceDurationUs = 12_000_000;

    public static ProjectFile Create(IReadOnlyList<string> assetPaths)
    {
        var assets = new List<MediaAsset>();
        var usable = assetPaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();

        foreach (var path in usable)
        {
            var id = "a" + (assets.Count + 1);
            if (File.Exists(path))
            {
                var info = MediaProbe.Inspect(path);
                if (info.Duration < TimelineMath.ToSeconds(MinimumSourceDurationUs))
                {
                    throw new InvalidOperationException(
                        $"the sample needs a source of at least {MinimumSourceDurationUs / 1_000_000} s; " +
                        $"{Path.GetFileName(path)} is {info.Duration:0.000} s");
                }

                assets.Add(MediaAsset.FromMediaInfo(id, info));
            }
            else
            {
                assets.Add(Synthetic(id, path));
            }
        }

        if (assets.Count == 0)
        {
            assets.Add(Synthetic("a1", Path.GetFullPath(Path.Combine("media", "test_20s.mp4"))));
        }

        var primary = assets[0];
        var secondary = assets.Count > 1 ? assets[1] : assets[0];

        var project = new ProjectFile
        {
            SchemaVersion = ProjectFile.CurrentSchemaVersion,
            Id = Guid.NewGuid().ToString("N"),
            Name = "Milestone A sample",
            CreatedUtcUs = ProjectFile.NowUtcUs,
            ModifiedUtcUs = ProjectFile.NowUtcUs,
            Canvas = new CanvasSpec { Width = 1920, Height = 1080, FpsNum = 30, FpsDen = 1 },
            Assets = assets,
            Tracks = new List<Track>
            {
                new()
                {
                    Id = "t1",
                    Name = "V1 main",
                    Kind = "video",
                    Index = 0,
                    Clips = new List<TimelineClip>
                    {
                        new() { Id = "c1", TrackId = "t1", AssetId = primary.Id, Name = "opening", TimelineStartUs = 0, SourceInUs = 1_000_000, SourceDurationUs = 4_000_000 },
                        // A deliberate 2.5 s gap between c1 (ends 4.0 s) and c2 (starts 6.5 s).
                        new() { Id = "c2", TrackId = "t1", AssetId = primary.Id, Name = "after the gap", TimelineStartUs = 6_500_000, SourceInUs = 8_000_000, SourceDurationUs = 3_000_000 },
                    },
                },
                new()
                {
                    Id = "t2",
                    Name = "V2 overlay",
                    Kind = "video",
                    Index = 1,
                    Clips = new List<TimelineClip>
                    {
                        new() { Id = "c3", TrackId = "t2", AssetId = secondary.Id, Name = "overlay", TimelineStartUs = 2_000_000, SourceInUs = 500_000, SourceDurationUs = 2_000_000 },
                    },
                },
            },
        };

        project = project.Normalized();
        var errors = ProjectValidator.Validate(project).Where(i => i.Severity == ValidationSeverity.Error).ToList();
        if (errors.Count > 0)
        {
            throw new InvalidOperationException("the sample project is invalid: " + string.Join("; ", errors.Select(e => e.Message)));
        }

        return project;
    }

    /// <summary>An asset entry with no file behind it, so a caller can create a sample without media.</summary>
    private static MediaAsset Synthetic(string id, string path) => new()
    {
        Id = id,
        Path = Path.GetFullPath(path),
        SizeBytes = 0,
        MtimeTicks = 0,
        DurationUs = 20_000_000,
        Width = 1280,
        Height = 720,
        FpsNum = 30,
        FpsDen = 1,
        HasAudio = true,
        AudioSampleRate = 48000,
        AudioChannels = 2,
    };
}

/// <summary>
/// The machine-readable view of a project used by the CLI and the tests. Derived values (durations,
/// ends, layer order) are computed from the document, never stored in it.
/// </summary>
public static class ProjectInfo
{
    public static string BuildJson(ProjectFile project, string? path, IEnumerable<ValidationIssue>? warnings = null)
    {
        var ordered = project.Tracks.OrderBy(t => t.Index).ToList();
        var payload = new
        {
            path = path is null ? null : Path.GetFullPath(path),
            schema_version = project.SchemaVersion,
            id = project.Id,
            name = project.Name,
            created_utc_us = project.CreatedUtcUs,
            modified_utc_us = project.ModifiedUtcUs,
            canvas = new
            {
                width = project.Canvas.Width,
                height = project.Canvas.Height,
                fps_num = project.Canvas.FpsNum,
                fps_den = project.Canvas.FpsDen,
                fps_den_value = project.Canvas.Fps,
                frame_duration_us = project.Canvas.FrameDurationUs,
            },
            duration_us = project.DurationUs,
            track_count = project.Tracks.Count,
            clip_count = project.AllClips.Count(),
            tracks = ordered.Select(t => new
            {
                id = t.Id,
                name = t.Name,
                kind = t.KindValue.ToString().ToLowerInvariant(),
                index = t.Index,
                muted = t.Muted,
                hidden = t.Hidden,
                locked = t.Locked,
                clip_count = t.Clips.Count,
                end_us = t.EndUs,
            }).ToList(),
            clips = ordered.SelectMany(t => t.Clips.OrderBy(c => c.TimelineStartUs).Select(c => new
            {
                id = c.Id,
                track_id = t.Id,
                track_index = t.Index,
                asset_id = c.AssetId,
                name = c.Name,
                enabled = c.Enabled,
                start_us = c.TimelineStartUs,
                source_in_us = c.SourceInUs,
                source_duration_us = c.SourceDurationUs,
                source_out_us = c.SourceOutUs,
                end_us = c.TimelineEndUs,
            })).ToList(),
            assets = project.Assets.Select(a => new
            {
                id = a.Id,
                path = a.Path,
                availability = a.Availability.ToString().ToLowerInvariant(),
                availability_detail = a.AvailabilityDetail,
                duration_us = a.DurationUs,
                width = a.Width,
                height = a.Height,
                fps_num = a.FpsNum,
                fps_den = a.FpsDen,
                has_audio = a.HasAudio,
            }).ToList(),
            warnings = (warnings ?? Array.Empty<ValidationIssue>()).Select(w => new
            {
                severity = w.Severity.ToString().ToLowerInvariant(),
                code = w.Code,
                message = w.Message,
            }).ToList(),
            errors = ProjectValidator.Validate(project)
                .Where(i => i.Severity == ValidationSeverity.Error)
                .Select(i => new { code = i.Code, message = i.Message })
                .ToList(),
        };

        return JsonSerializer.Serialize(payload, JsonOpts.Instance);
    }
}
