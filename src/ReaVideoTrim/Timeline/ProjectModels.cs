using System.Globalization;
using System.Text.Json.Serialization;

namespace ReaVideoTrim.Timeline;

/// <summary>
/// Output canvas: resolution plus a rational frame rate. Rational because 30000/1001 must round-trip
/// exactly; the project never stores 29.97 as a float.
/// </summary>
public sealed record CanvasSpec
{
    [JsonPropertyName("width")] public int Width { get; init; } = 1920;

    [JsonPropertyName("height")] public int Height { get; init; } = 1080;

    [JsonPropertyName("fps_num")] public int FpsNum { get; init; } = 30;

    [JsonPropertyName("fps_den")] public int FpsDen { get; init; } = 1;

    [JsonIgnore] public double Fps => FpsDen > 0 ? (double)FpsNum / FpsDen : 0;

    [JsonIgnore] public long FrameDurationUs => TimelineMath.FrameDurationUs(FpsNum, FpsDen);
}

public enum MediaAvailability
{
    /// <summary>Not checked yet.</summary>
    Unknown = 0,

    /// <summary>The file is where the project says it is, with the recorded size.</summary>
    Available = 1,

    /// <summary>Nothing exists at the recorded path.</summary>
    Missing = 2,

    /// <summary>A file exists but its size or timestamp differs from the import record.</summary>
    Changed = 3,
}

/// <summary>
/// A source file referenced by the timeline. Identity is the id; the path/size/mtime triple is how a
/// later load notices that the file moved or changed underneath the project.
/// </summary>
public sealed class MediaAsset
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;

    [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;

    [JsonPropertyName("size_bytes")] public long SizeBytes { get; init; }

    [JsonPropertyName("mtime_ticks")] public long MtimeTicks { get; init; }

    [JsonPropertyName("duration_us")] public long DurationUs { get; init; }

    [JsonPropertyName("width")] public int Width { get; init; }

    [JsonPropertyName("height")] public int Height { get; init; }

    [JsonPropertyName("fps_num")] public int FpsNum { get; init; }

    [JsonPropertyName("fps_den")] public int FpsDen { get; init; } = 1;

    [JsonPropertyName("has_audio")] public bool HasAudio { get; init; }

    [JsonPropertyName("audio_sample_rate")] public int AudioSampleRate { get; init; }

    [JsonPropertyName("audio_channels")] public int AudioChannels { get; init; }

    /// <summary>Computed at load; never written to the file, so a moved drive cannot be "saved in".</summary>
    [JsonIgnore] public MediaAvailability Availability { get; set; } = MediaAvailability.Unknown;

    [JsonIgnore] public string AvailabilityDetail { get; set; } = string.Empty;

    [JsonIgnore] public double Fps => FpsDen > 0 ? (double)FpsNum / FpsDen : 0;

    [JsonIgnore] public string FileName => System.IO.Path.GetFileName(Path);

    /// <summary>
    /// The media list is drawn by hand but its items still reach UI Automation and logs as the object's
    /// text, where the default was the type name for every row.
    /// </summary>
    public override string ToString() =>
        $"{FileName} ({TimelineMath.FormatTimecode(DurationUs)}, {Width}x{Height})";

    public MediaAsset Clone() => (MediaAsset)MemberwiseClone();

    /// <summary>
    /// Compares the recorded identity with the file on disk. Availability is a warning, never a load
    /// failure: a project whose media is offline must still open so the user can relink it.
    /// </summary>
    public void RefreshAvailability()
    {
        AvailabilityDetail = string.Empty;

        if (string.IsNullOrWhiteSpace(Path))
        {
            Availability = MediaAvailability.Missing;
            AvailabilityDetail = "the asset has no path";
            return;
        }

        var info = new FileInfo(Path);
        if (!info.Exists)
        {
            Availability = MediaAvailability.Missing;
            AvailabilityDetail = "no file at " + Path;
            return;
        }

        if (SizeBytes > 0 && info.Length != SizeBytes)
        {
            Availability = MediaAvailability.Changed;
            AvailabilityDetail = string.Format(CultureInfo.InvariantCulture,
                "size is {0} bytes but the project recorded {1}", info.Length, SizeBytes);
            return;
        }

        Availability = MediaAvailability.Available;
    }

    public static MediaAsset FromMediaInfo(string id, MediaInfo info)
    {
        var (num, den) = RationalFromDouble(info.FrameRate);
        var file = new FileInfo(info.Path);
        return new MediaAsset
        {
            Id = id,
            Path = System.IO.Path.GetFullPath(info.Path),
            SizeBytes = file.Exists ? file.Length : info.FileSize,
            MtimeTicks = file.Exists ? file.LastWriteTimeUtc.Ticks : 0,
            DurationUs = TimelineMath.FromSeconds(info.Duration),
            Width = info.Width,
            Height = info.Height,
            FpsNum = num,
            FpsDen = den,
            HasAudio = info.HasAudio,
            AudioSampleRate = info.AudioSampleRate,
            AudioChannels = info.AudioChannels,
        };
    }

    /// <summary>
    /// Rational approximation for the frame rates that actually occur. Exact table first (29.97 is
    /// 30000/1001, not 2997/100), then a continued-fraction search with a bounded denominator so
    /// nothing else degrades into 12000/1000.
    /// </summary>
    public static (int Num, int Den) RationalFromDouble(double fps)
    {
        if (fps <= 0 || double.IsNaN(fps))
        {
            return (0, 1);
        }

        var known = new (double Fps, int Num, int Den)[]
        {
            (23.976, 24000, 1001), (29.97, 30000, 1001), (59.94, 60000, 1001),
            (119.88, 120000, 1001), (47.952, 48000, 1001),
            (24, 24, 1), (25, 25, 1), (30, 30, 1), (48, 48, 1), (50, 50, 1), (60, 60, 1), (120, 120, 1),
        };

        foreach (var entry in known)
        {
            if (Math.Abs(fps - entry.Fps) < 0.005)
            {
                return (entry.Num, entry.Den);
            }
        }

        // Continued fractions, bounded denominator.
        var bestNum = (int)Math.Round(fps);
        var bestDen = 1;
        var bestError = Math.Abs(fps - bestNum);
        for (var den = 2; den <= 1001; den++)
        {
            var num = (int)Math.Round(fps * den);
            var error = Math.Abs(fps - num / (double)den);
            if (error < bestError - 1e-12)
            {
                bestNum = num;
                bestDen = den;
                bestError = error;
            }
        }

        return (bestNum, bestDen);
    }
}

public enum TrackKind
{
    Video = 0,
    Audio = 1,
}

public sealed class Track
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;

    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;

    /// <summary>"video" or "audio" in the file.</summary>
    [JsonPropertyName("kind")] public string Kind { get; init; } = "video";

    /// <summary>Layer order: 0 is the bottom track.</summary>
    [JsonPropertyName("index")] public int Index { get; init; }

    [JsonPropertyName("muted")] public bool Muted { get; init; }

    [JsonPropertyName("hidden")] public bool Hidden { get; init; }

    [JsonPropertyName("locked")] public bool Locked { get; init; }

    [JsonPropertyName("clips")] public List<TimelineClip> Clips { get; init; } = new();

    [JsonIgnore] public TrackKind KindValue => Kind.Equals("audio", StringComparison.OrdinalIgnoreCase) ? TrackKind.Audio : TrackKind.Video;

    public Track Clone() => new()
    {
        Id = Id,
        Name = Name,
        Kind = Kind,
        Index = Index,
        Muted = Muted,
        Hidden = Hidden,
        Locked = Locked,
        Clips = Clips.Select(c => c.Copy()).ToList(),
    };

    public long EndUs => Clips.Count == 0 ? 0 : Clips.Max(c => c.TimelineEndUs);
}

/// <summary>
/// One placed piece of media. The source range is stored as in-point plus duration rather than
/// in/out: duration is the quantity every edit and the split arithmetic needs, and storing both in
/// and out invites them to disagree.
/// </summary>
public sealed record TimelineClip
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;

    [JsonPropertyName("track_id")] public string TrackId { get; init; } = string.Empty;

    [JsonPropertyName("asset_id")] public string AssetId { get; init; } = string.Empty;

    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;

    [JsonPropertyName("enabled")] public bool Enabled { get; init; } = true;

    [JsonPropertyName("timeline_start_us")] public long TimelineStartUs { get; init; }

    [JsonPropertyName("source_in_us")] public long SourceInUs { get; init; }

    [JsonPropertyName("source_duration_us")] public long SourceDurationUs { get; init; }

    /// <summary>
    /// Playback rate relative to the source. Source in/out always describe the unmodified media;
    /// this value changes only how much timeline time that source span occupies.
    /// </summary>
    [JsonPropertyName("speed_ratio")] public double SpeedRatio { get; init; } = 1.0;

    /// <summary>Linear audio gain. One is unity (0 dB); four is the +12 dB maximum.</summary>
    [JsonPropertyName("volume")] public double Volume { get; init; } = 1.0;

    /// <summary>Stereo balance from -1 (left) through zero (centre) to +1 (right).</summary>
    [JsonPropertyName("pan")] public double Pan { get; init; }

    /// <summary>Timeline-time audio fade at the head of the clip.</summary>
    [JsonPropertyName("fade_in_duration_us")] public long FadeInDurationUs { get; init; }

    /// <summary>Timeline-time audio fade at the tail of the clip.</summary>
    [JsonPropertyName("fade_out_duration_us")] public long FadeOutDurationUs { get; init; }

    /// <summary>Uniform visual zoom. One is the fitted source size; values are bounded by validation.</summary>
    [JsonPropertyName("scale")] public double Scale { get; init; } = 1.0;

    /// <summary>Video layer alpha from transparent (zero) to fully opaque (one).</summary>
    [JsonPropertyName("opacity")] public double Opacity { get; init; } = 1.0;

    /// <summary>Clockwise visual rotation around the output canvas centre, in degrees.</summary>
    [JsonPropertyName("rotation_degrees")] public double RotationDegrees { get; init; }

    /// <summary>Duration occupied on the timeline after speed remapping, rounded deterministically.</summary>
    [JsonIgnore] public long TimelineDurationUs => TimelineMath.TimelineDurationUs(SourceDurationUs, SpeedRatio);

    [JsonIgnore] public long TimelineEndUs => TimelineStartUs + TimelineDurationUs;

    [JsonIgnore] public long SourceOutUs => SourceInUs + SourceDurationUs;

    /// <summary>Maps a relative timeline offset to its source-media offset for this clip.</summary>
    public long TimelineOffsetToSourceUs(long timelineOffsetUs) =>
        TimelineMath.TimelineOffsetToSourceUs(timelineOffsetUs, SpeedRatio, SourceDurationUs);

    public TimelineClip Copy() => this with { };
}

/// <summary>
/// The project document. All timeline times are integer microseconds; the only doubles in here are
/// display helpers and the rational fps, which is stored as two integers.
/// </summary>
public sealed class ProjectFile
{
    public const int CurrentSchemaVersion = 1;

    [JsonPropertyName("schema_version")] public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;

    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;

    [JsonPropertyName("created_utc_us")] public long CreatedUtcUs { get; init; }

    /// <summary>
    /// The only mutable field in the document: saving stamps it. Everything else is init-only so an
    /// edit has to produce a new project rather than quietly rewriting the current one.
    /// </summary>
    [JsonPropertyName("modified_utc_us")] public long ModifiedUtcUs { get; set; }

    [JsonPropertyName("canvas")] public CanvasSpec Canvas { get; init; } = new();

    [JsonPropertyName("assets")] public List<MediaAsset> Assets { get; init; } = new();

    [JsonPropertyName("tracks")] public List<Track> Tracks { get; init; } = new();

    [JsonIgnore] public long DurationUs => Tracks.Count == 0 ? 0 : Tracks.Max(t => t.EndUs);

    [JsonIgnore] public IEnumerable<TimelineClip> AllClips => Tracks.SelectMany(t => t.Clips);

    public static long NowUtcUs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000L;

    public ProjectFile Clone() => new()
    {
        SchemaVersion = SchemaVersion,
        Id = Id,
        Name = Name,
        CreatedUtcUs = CreatedUtcUs,
        ModifiedUtcUs = ModifiedUtcUs,
        Canvas = Canvas with { },
        Assets = Assets.Select(a => a.Clone()).ToList(),
        Tracks = Tracks.Select(t => t.Clone()).ToList(),
    };

    public Track? FindTrack(string trackId) =>
        Tracks.FirstOrDefault(t => string.Equals(t.Id, trackId, StringComparison.Ordinal));

    public (Track Track, TimelineClip Clip)? FindClip(string clipId)
    {
        foreach (var track in Tracks)
        {
            var clip = track.Clips.FirstOrDefault(c => string.Equals(c.Id, clipId, StringComparison.Ordinal));
            if (clip is not null)
            {
                return (track, clip);
            }
        }

        return null;
    }

    public MediaAsset? FindAsset(string assetId) =>
        Assets.FirstOrDefault(a => string.Equals(a.Id, assetId, StringComparison.Ordinal));

    /// <summary>Refreshes every asset's availability and returns the warnings that resulted.</summary>
    public List<ValidationIssue> RefreshAvailability()
    {
        var issues = new List<ValidationIssue>();
        foreach (var asset in Assets)
        {
            asset.RefreshAvailability();
            if (asset.Availability is MediaAvailability.Missing or MediaAvailability.Changed)
            {
                issues.Add(new ValidationIssue(ValidationSeverity.Warning,
                    asset.Availability == MediaAvailability.Missing ? "media_missing" : "media_changed",
                    $"asset '{asset.Id}' ({asset.FileName}): {asset.AvailabilityDetail}",
                    AssetId: asset.Id));
            }
        }

        return issues;
    }

    /// <summary>
    /// Returns a copy with tracks ordered by layer, clips ordered by start time and layers renumbered
    /// 0..n-1. It deliberately does NOT mutate <c>this</c>: undo history holds references to documents
    /// that were current when an edit happened, so an in-place normalise could reorder a snapshot
    /// behind the history's back and make a later undo restore something the user never saw.
    /// </summary>
    public ProjectFile Normalized()
    {
        var ordered = Tracks.OrderBy(t => t.Index).ThenBy(t => t.Id, StringComparer.Ordinal).ToList();
        var tracks = new List<Track>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            var track = ordered[i];
            var clips = track.Clips
                .OrderBy(c => c.TimelineStartUs)
                .ThenBy(c => c.Id, StringComparer.Ordinal)
                .Select(c => c.Copy())
                .ToList();
            tracks.Add(new Track
            {
                Id = track.Id,
                Name = track.Name,
                Kind = track.Kind,
                Index = i,
                Muted = track.Muted,
                Hidden = track.Hidden,
                Locked = track.Locked,
                Clips = clips,
            });
        }

        return new ProjectFile
        {
            SchemaVersion = SchemaVersion,
            Id = Id,
            Name = Name,
            CreatedUtcUs = CreatedUtcUs,
            ModifiedUtcUs = ModifiedUtcUs,
            Canvas = Canvas with { },
            Assets = Assets.Select(a => a.Clone()).ToList(),
            Tracks = tracks,
        };
    }
}

public enum ValidationSeverity
{
    Error = 0,
    Warning = 1,
}

public sealed record ValidationIssue(
    ValidationSeverity Severity,
    string Code,
    string Message,
    string? TrackId = null,
    string? ClipId = null,
    string? AssetId = null)
{
    public override string ToString() => $"{Severity.ToString().ToLowerInvariant()} {Code}: {Message}";
}

/// <summary>
/// Every invariant the document must satisfy. The editor runs this after each edit and the loader
/// runs it before handing a project to anything else, so a malformed document is rejected instead of
/// rendered.
/// </summary>
public static class ProjectValidator
{
    public static List<ValidationIssue> Validate(ProjectFile? project)
    {
        var issues = new List<ValidationIssue>();
        if (project is null)
        {
            issues.Add(new ValidationIssue(ValidationSeverity.Error, "null_project", "the project is null"));
            return issues;
        }

        if (project.SchemaVersion != ProjectFile.CurrentSchemaVersion)
        {
            issues.Add(new ValidationIssue(ValidationSeverity.Error, "unsupported_version",
                $"schema_version {project.SchemaVersion} is not supported (this build writes {ProjectFile.CurrentSchemaVersion})"));
        }

        if (string.IsNullOrWhiteSpace(project.Id))
        {
            issues.Add(new ValidationIssue(ValidationSeverity.Error, "missing_project_id", "the project has no id"));
        }

        if (project.CreatedUtcUs < 0 || project.ModifiedUtcUs < 0)
        {
            issues.Add(new ValidationIssue(ValidationSeverity.Error, "negative_timestamp",
                "created_utc_us and modified_utc_us must not be negative"));
        }

        if (project.Canvas is null)
        {
            issues.Add(new ValidationIssue(ValidationSeverity.Error, "missing_canvas", "the project has no canvas"));
        }
        else
        {
            if (project.Canvas.Width <= 0 || project.Canvas.Height <= 0)
            {
                issues.Add(new ValidationIssue(ValidationSeverity.Error, "invalid_canvas",
                    $"canvas is {project.Canvas.Width}x{project.Canvas.Height}; both sides must be positive"));
            }

            if (project.Canvas.FpsNum <= 0 || project.Canvas.FpsDen <= 0)
            {
                issues.Add(new ValidationIssue(ValidationSeverity.Error, "invalid_canvas_fps",
                    $"canvas frame rate {project.Canvas.FpsNum}/{project.Canvas.FpsDen} is not a positive rational"));
            }
        }

        var assetIds = new HashSet<string>(StringComparer.Ordinal);
        // Looked up once per asset, not once per clip: a linear search inside the clip loop made
        // validation quadratic, which a 10 000-clip timeline cannot afford on every edit.
        var assetsById = new Dictionary<string, MediaAsset>(StringComparer.Ordinal);
        foreach (var asset in project.Assets)
        {
            if (string.IsNullOrWhiteSpace(asset.Id))
            {
                issues.Add(new ValidationIssue(ValidationSeverity.Error, "missing_asset_id", "an asset has no id", AssetId: asset.Id));
                continue;
            }

            if (!assetIds.Add(asset.Id))
            {
                issues.Add(new ValidationIssue(ValidationSeverity.Error, "duplicate_asset_id",
                    $"asset id '{asset.Id}' is used more than once", AssetId: asset.Id));
            }
            else
            {
                assetsById[asset.Id] = asset;
            }

            if (string.IsNullOrWhiteSpace(asset.Path))
            {
                issues.Add(new ValidationIssue(ValidationSeverity.Error, "missing_asset_path",
                    $"asset '{asset.Id}' has no path", AssetId: asset.Id));
            }

            if (asset.DurationUs <= 0)
            {
                issues.Add(new ValidationIssue(ValidationSeverity.Error, "invalid_asset_duration",
                    $"asset '{asset.Id}' has duration {asset.DurationUs} us; it must be positive", AssetId: asset.Id));
            }

            if (asset.Width < 0 || asset.Height < 0)
            {
                issues.Add(new ValidationIssue(ValidationSeverity.Error, "invalid_asset_size",
                    $"asset '{asset.Id}' has a negative dimension", AssetId: asset.Id));
            }

            if (asset.FpsNum < 0 || asset.FpsDen < 0)
            {
                issues.Add(new ValidationIssue(ValidationSeverity.Error, "invalid_asset_fps",
                    $"asset '{asset.Id}' has a negative frame rate component", AssetId: asset.Id));
            }

            if (asset.AudioSampleRate < 0 || asset.AudioChannels < 0)
            {
                issues.Add(new ValidationIssue(ValidationSeverity.Error, "invalid_asset_audio",
                    $"asset '{asset.Id}' has a negative audio property", AssetId: asset.Id));
            }
        }

        var trackIds = new HashSet<string>(StringComparer.Ordinal);
        var clipIds = new HashSet<string>(StringComparer.Ordinal);
        var usedIndices = new HashSet<int>();

        foreach (var track in project.Tracks)
        {
            if (string.IsNullOrWhiteSpace(track.Id))
            {
                issues.Add(new ValidationIssue(ValidationSeverity.Error, "missing_track_id", "a track has no id"));
            }
            else if (!trackIds.Add(track.Id))
            {
                issues.Add(new ValidationIssue(ValidationSeverity.Error, "duplicate_track_id",
                    $"track id '{track.Id}' is used more than once", TrackId: track.Id));
            }

            var kind = (track.Kind ?? string.Empty).Trim().ToLowerInvariant();
            if (kind != "video" && kind != "audio")
            {
                issues.Add(new ValidationIssue(ValidationSeverity.Error, "invalid_track_kind",
                    $"track '{track.Id}' has kind '{track.Kind}'; use \"video\" or \"audio\"", TrackId: track.Id));
            }

            if (track.Index < 0)
            {
                issues.Add(new ValidationIssue(ValidationSeverity.Error, "negative_track_index",
                    $"track '{track.Id}' has index {track.Index}", TrackId: track.Id));
            }
            else if (!usedIndices.Add(track.Index))
            {
                issues.Add(new ValidationIssue(ValidationSeverity.Error, "duplicate_track_index",
                    $"track layer {track.Index} is used more than once", TrackId: track.Id));
            }

            var ordered = track.Clips.OrderBy(c => c.TimelineStartUs).ToList();
            for (var i = 0; i < ordered.Count; i++)
            {
                var clip = ordered[i];

                if (string.IsNullOrWhiteSpace(clip.Id))
                {
                    issues.Add(new ValidationIssue(ValidationSeverity.Error, "missing_clip_id",
                        $"a clip on track '{track.Id}' has no id", TrackId: track.Id));
                }
                else if (!clipIds.Add(clip.Id))
                {
                    issues.Add(new ValidationIssue(ValidationSeverity.Error, "duplicate_clip_id",
                        $"clip id '{clip.Id}' is used more than once", TrackId: track.Id, ClipId: clip.Id));
                }

                if (!string.Equals(clip.TrackId, track.Id, StringComparison.Ordinal))
                {
                    issues.Add(new ValidationIssue(ValidationSeverity.Error, "clip_track_mismatch",
                        $"clip '{clip.Id}' says it is on track '{clip.TrackId}' but is stored on '{track.Id}'",
                        TrackId: track.Id, ClipId: clip.Id));
                }

                assetsById.TryGetValue(clip.AssetId, out var asset);
                if (asset is null)
                {
                    issues.Add(new ValidationIssue(ValidationSeverity.Error, "unknown_asset",
                        $"clip '{clip.Id}' references asset '{clip.AssetId}', which is not in the project",
                        TrackId: track.Id, ClipId: clip.Id, AssetId: clip.AssetId));
                }

                if (clip.SourceDurationUs <= 0)
                {
                    issues.Add(new ValidationIssue(ValidationSeverity.Error, "zero_duration",
                        $"clip '{clip.Id}' has a source duration of {clip.SourceDurationUs} us; it must be positive",
                        TrackId: track.Id, ClipId: clip.Id));
                }

                if (!double.IsFinite(clip.SpeedRatio) || clip.SpeedRatio < TimelineMath.MinSpeedRatio || clip.SpeedRatio > TimelineMath.MaxSpeedRatio)
                {
                    issues.Add(new ValidationIssue(ValidationSeverity.Error, "invalid_clip_speed",
                        $"clip '{clip.Id}' has speed {clip.SpeedRatio:0.###}; use a value from {TimelineMath.MinSpeedRatio:0.##} to {TimelineMath.MaxSpeedRatio:0.##}",
                        TrackId: track.Id, ClipId: clip.Id));
                }

                if (!double.IsFinite(clip.Volume) || clip.Volume < 0 || clip.Volume > 4)
                {
                    issues.Add(new ValidationIssue(ValidationSeverity.Error, "invalid_clip_volume",
                        $"clip '{clip.Id}' has volume {clip.Volume:0.###}; use a value from 0 to 4",
                        TrackId: track.Id, ClipId: clip.Id));
                }

                if (!double.IsFinite(clip.Pan) || clip.Pan < -1 || clip.Pan > 1)
                {
                    issues.Add(new ValidationIssue(ValidationSeverity.Error, "invalid_clip_pan",
                        $"clip '{clip.Id}' has pan {clip.Pan:0.###}; use a value from -1 to 1",
                        TrackId: track.Id, ClipId: clip.Id));
                }

                if (clip.FadeInDurationUs < 0 || clip.FadeInDurationUs > clip.TimelineDurationUs
                    || clip.FadeOutDurationUs < 0 || clip.FadeOutDurationUs > clip.TimelineDurationUs)
                {
                    issues.Add(new ValidationIssue(ValidationSeverity.Error, "invalid_clip_fade",
                        $"clip '{clip.Id}' has fades outside 0..{clip.TimelineDurationUs} us",
                        TrackId: track.Id, ClipId: clip.Id));
                }

                if (clip.SourceInUs < 0)
                {
                    issues.Add(new ValidationIssue(ValidationSeverity.Error, "negative_source_in",
                        $"clip '{clip.Id}' has source_in_us {clip.SourceInUs}", TrackId: track.Id, ClipId: clip.Id));
                }

                if (clip.TimelineStartUs < 0)
                {
                    issues.Add(new ValidationIssue(ValidationSeverity.Error, "negative_timeline_start",
                        $"clip '{clip.Id}' starts at {clip.TimelineStartUs} us", TrackId: track.Id, ClipId: clip.Id));
                }

                if (!double.IsFinite(clip.Scale) || clip.Scale < 0.1 || clip.Scale > 4.0)
                {
                    issues.Add(new ValidationIssue(ValidationSeverity.Error, "invalid_clip_scale",
                        $"clip '{clip.Id}' has scale {clip.Scale:0.###}; use a value from 0.1 to 4",
                        TrackId: track.Id, ClipId: clip.Id));
                }

                if (!double.IsFinite(clip.Opacity) || clip.Opacity < 0 || clip.Opacity > 1)
                {
                    issues.Add(new ValidationIssue(ValidationSeverity.Error, "invalid_clip_opacity",
                        $"clip '{clip.Id}' has opacity {clip.Opacity:0.###}; use a value from 0 to 1",
                        TrackId: track.Id, ClipId: clip.Id));
                }

                if (!double.IsFinite(clip.RotationDegrees) || clip.RotationDegrees < -180 || clip.RotationDegrees > 180)
                {
                    issues.Add(new ValidationIssue(ValidationSeverity.Error, "invalid_clip_rotation",
                        $"clip '{clip.Id}' has rotation {clip.RotationDegrees:0.###}; use a value from -180 to 180 degrees",
                        TrackId: track.Id, ClipId: clip.Id));
                }

                if (asset is not null && clip.SourceOutUs > asset.DurationUs)
                {
                    issues.Add(new ValidationIssue(ValidationSeverity.Error, "source_range_exceeds_media",
                        $"clip '{clip.Id}' uses source {clip.SourceInUs}..{clip.SourceOutUs} us but asset '{asset.Id}' is {asset.DurationUs} us long",
                        TrackId: track.Id, ClipId: clip.Id, AssetId: asset.Id));
                }

                if (i > 0)
                {
                    var previous = ordered[i - 1];
                    if (previous.TimelineEndUs > clip.TimelineStartUs)
                    {
                        issues.Add(new ValidationIssue(ValidationSeverity.Error, "overlapping_clips",
                            $"clips '{previous.Id}' and '{clip.Id}' overlap on track '{track.Id}' " +
                            $"({previous.TimelineStartUs}..{previous.TimelineEndUs} vs {clip.TimelineStartUs}..{clip.TimelineEndUs} us)",
                            TrackId: track.Id, ClipId: clip.Id));
                    }
                }
            }
        }

        var expectedIndex = 0;
        foreach (var index in usedIndices.OrderBy(i => i))
        {
            if (index != expectedIndex)
            {
                issues.Add(new ValidationIssue(ValidationSeverity.Error, "track_index_gap",
                    $"track layers are not contiguous: expected {expectedIndex}, found {index}"));
                break;
            }

            expectedIndex++;
        }

        return issues;
    }

    public static bool HasErrors(IEnumerable<ValidationIssue> issues) =>
        issues.Any(i => i.Severity == ValidationSeverity.Error);
}
