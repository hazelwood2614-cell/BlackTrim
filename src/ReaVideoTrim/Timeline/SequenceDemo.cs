using System.Text.Json;

namespace ReaVideoTrim.Timeline;

/// <summary>
/// Builds the Milestone B fixture project from media that the test script generates:
///
///   V1  clipA  0.0-4.0 s   1280x720 red, counter, 440 Hz     (first frame of the sequence)
///       gap    4.0-6.0 s    (nothing on V1)
///       clipB  6.0-10.0 s  854x480 blue, counter, 880 Hz      (last frame of the sequence)
///   V2  clipC  2.0-5.0 s   480x640 portrait green, counter, silent
///                             overlaps clipA 2.0-4.0 (layer precedence)
///                             sits alone 4.0-5.0 (letterbox + transparency over black)
///   V3  clipD  1.0-9.0 s   640x360 magenta, counter, 2 kHz   (track hidden AND muted)
///   A1  tone1  1.0-4.5 s   1000 Hz   } audio bed, with a deliberate hole so 5.0-6.0 s is
///       tone2  6.0-9.5 s   1200 Hz   } black and silent at the same time
///
/// The overlap, the portrait source, the hidden track and the silent hole each exist so a test can
/// prove one specific behaviour instead of inferring it from a duration.
/// </summary>
public static class SequenceDemo
{
    public const string Canvas = "1920x1080@30";

    public static ProjectFile Create(string mediaDirectory)
    {
        var dir = Path.GetFullPath(mediaDirectory);
        var files = new Dictionary<string, string>
        {
            ["a"] = Path.Combine(dir, "seqA_1280x720_red.mp4"),
            ["b"] = Path.Combine(dir, "seqB_854x480_blue.mp4"),
            ["c"] = Path.Combine(dir, "seqC_480x640_green.mp4"),
            ["d"] = Path.Combine(dir, "seqD_640x360_magenta.mp4"),
            ["t1"] = Path.Combine(dir, "tone1_1000hz.wav"),
            ["t2"] = Path.Combine(dir, "tone2_1200hz.wav"),
        };

        var missing = files.Where(f => !File.Exists(f.Value)).Select(f => f.Value).ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException("the demo media is not present: " + string.Join(", ", missing));
        }

        var assets = files.ToDictionary(
            f => f.Key,
            f => MediaAsset.FromMediaInfo("asset-" + f.Key, MediaProbe.Inspect(f.Value)),
            StringComparer.Ordinal);

        var project = new ProjectFile
        {
            SchemaVersion = ProjectFile.CurrentSchemaVersion,
            Id = Guid.NewGuid().ToString("N"),
            Name = "Milestone B sequence fixture",
            CreatedUtcUs = ProjectFile.NowUtcUs,
            ModifiedUtcUs = ProjectFile.NowUtcUs,
            Canvas = new CanvasSpec { Width = 1920, Height = 1080, FpsNum = 30, FpsDen = 1 },
            Assets = assets.Values.ToList(),
            Tracks = new List<Track>
            {
                new()
                {
                    Id = "v1", Name = "V1", Kind = "video", Index = 0,
                    Clips = new List<TimelineClip>
                    {
                        Clip("c-a", "v1", "asset-a", 0, 0, 4_000_000, "A red 1280x720"),
                        Clip("c-b", "v1", "asset-b", 6_000_000, 0, 4_000_000, "B blue 854x480"),
                    },
                },
                new()
                {
                    Id = "v2", Name = "V2", Kind = "video", Index = 1,
                    Clips = new List<TimelineClip>
                    {
                        Clip("c-c", "v2", "asset-c", 2_000_000, 0, 3_000_000, "C green 480x640 portrait"),
                    },
                },
                new()
                {
                    Id = "v3", Name = "V3 hidden", Kind = "video", Index = 2, Hidden = true, Muted = true,
                    Clips = new List<TimelineClip>
                    {
                        Clip("c-d", "v3", "asset-d", 1_000_000, 0, 8_000_000, "D magenta (must not render)"),
                    },
                },
                new()
                {
                    Id = "a1", Name = "A1", Kind = "audio", Index = 3,
                    Clips = new List<TimelineClip>
                    {
                        Clip("c-e1", "a1", "asset-t1", 1_000_000, 0, 3_500_000, "tone 1000 Hz"),
                        Clip("c-e2", "a1", "asset-t2", 6_000_000, 0, 3_500_000, "tone 1200 Hz"),
                    },
                },
            },
        };

        project = project.Normalized();
        var errors = ProjectValidator.Validate(project).Where(i => i.Severity == ValidationSeverity.Error).ToList();
        if (errors.Count > 0)
        {
            throw new InvalidOperationException("the demo project is invalid: " + string.Join("; ", errors.Select(e => e.Message)));
        }

        return project;
    }

    private static TimelineClip Clip(string id, string track, string asset, long startUs, long inUs, long durationUs, string name) => new()
    {
        Id = id,
        TrackId = track,
        AssetId = asset,
        Name = name,
        TimelineStartUs = startUs,
        SourceInUs = inUs,
        SourceDurationUs = durationUs,
    };
}

/// <summary>Machine-readable views of the evaluator, used by the CLI and the tests.</summary>
public static class SequenceInfo
{
    public static string BuildJson(ProjectFile project, string? path)
    {
        var segments = SequenceEvaluator.Segments(project);
        var missing = SequenceEvaluator.MissingMedia(project);

        var payload = new
        {
            path = path is null ? null : System.IO.Path.GetFullPath(path),
            name = project.Name,
            canvas = new
            {
                width = project.Canvas.Width,
                height = project.Canvas.Height,
                fps_num = project.Canvas.FpsNum,
                fps_den = project.Canvas.FpsDen,
            },
            duration_us = project.DurationUs,
            total_frames = SequenceEvaluator.TotalFrames(project),
            rendered_duration_us = SequenceEvaluator.RenderedDurationUs(project),
            segment_count = segments.Count,
            gap_segments = segments.Count(s => s.IsGap),
            segments = segments.Select(s => new
            {
                index = s.StartFrame,
                start_frame = s.StartFrame,
                end_frame = s.EndFrame,
                frames = s.FrameCount,
                start_us = s.StartUs,
                end_us = s.EndUs,
                gap = s.IsGap,
                video = s.VideoLayers.Select(l => new
                {
                    clip = l.Clip.Id,
                    track = l.Track.Id,
                    track_index = l.Track.Index,
                    asset = l.Clip.AssetId,
                    source_us = l.SourceTimeUs,
                }).ToList(),
                audio = s.AudioLayers.Select(l => new
                {
                    clip = l.Clip.Id,
                    track = l.Track.Id,
                    asset = l.Clip.AssetId,
                    source_us = l.SourceTimeUs,
                }).ToList(),
            }).ToList(),
            missing_media = missing.Select(m => new { code = m.Code, message = m.Message }).ToList(),
            errors = ProjectValidator.Validate(project)
                .Where(i => i.Severity == ValidationSeverity.Error)
                .Select(i => new { code = i.Code, message = i.Message })
                .ToList(),
        };

        return JsonSerializer.Serialize(payload, JsonOpts.Instance);
    }

    public static string BuildEvaluationJson(ProjectFile project, long atUs)
    {
        var composition = SequenceEvaluator.Evaluate(project, atUs);
        var payload = new
        {
            at_us = atUs,
            frame_index = composition.FrameIndex,
            canvas = new { width = project.Canvas.Width, height = project.Canvas.Height },
            gap = composition.IsGap,
            video = composition.VideoLayers.Select(l => new
            {
                clip = l.Clip.Id,
                track = l.Track.Id,
                track_index = l.Track.Index,
                asset = l.Clip.AssetId,
                source_us = l.SourceTimeUs,
                start_us = l.Clip.TimelineStartUs,
                end_us = l.Clip.TimelineEndUs,
            }).ToList(),
            audio = composition.AudioLayers.Select(l => new
            {
                clip = l.Clip.Id,
                track = l.Track.Id,
                asset = l.Clip.AssetId,
                source_us = l.SourceTimeUs,
            }).ToList(),
        };

        return JsonSerializer.Serialize(payload, JsonOpts.Instance);
    }
}
