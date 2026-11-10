using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ReaVideoTrim.Timeline;

/// <summary>Persisted workspace details that are intentionally outside the timeline model.</summary>
public sealed record WorkspaceState
{
    [JsonPropertyName("playhead_us")] public long PlayheadUs { get; init; }
    [JsonPropertyName("pixels_per_second")] public double PixelsPerSecond { get; init; } = 100;
    [JsonPropertyName("scroll_us")] public long ScrollUs { get; init; }
}

/// <summary>Versioned user-facing project envelope. Its timeline remains compatible with .reatl.</summary>
public sealed record ReaProjectDocument
{
    public const int CurrentFormatVersion = 1;
    [JsonPropertyName("format_version")] public int FormatVersion { get; init; } = CurrentFormatVersion;
    [JsonPropertyName("timeline")] public ProjectFile Timeline { get; init; } = new();
    [JsonPropertyName("workspace")] public WorkspaceState Workspace { get; init; } = new();
}

public sealed record ReaProjectLoadResult(bool Ok, ProjectFile? Project, WorkspaceState? Workspace,
    string Path, string? ErrorCode = null, string? Message = null)
{
    public List<ValidationIssue> Warnings { get; init; } = new();
}

/// <summary>
/// Transactional .reaproj persistence. Asset paths are stored relative to the project when possible,
/// then resolved to absolute paths before the timeline model is handed to the rest of the application.
/// </summary>
public static class ProjectSerialization
{
    public const string Extension = ".reaproj";
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, AllowTrailingCommas = false };

    public static ProjectFile Save(ProjectFile project, WorkspaceState workspace, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ProjectFormatException("invalid_path", "no output path was given");
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath) ?? throw new ProjectFormatException("invalid_path", "the path has no directory");
        var errors = ProjectValidator.Validate(project).Where(x => x.Severity == ValidationSeverity.Error).ToList();
        if (errors.Count > 0) throw new ProjectFormatException("invalid_project", string.Join("; ", errors.Select(x => x.Message)));

        var stamped = project.Normalized();
        stamped.ModifiedUtcUs = Math.Max(ProjectFile.NowUtcUs, stamped.CreatedUtcUs);
        var portable = MakePortable(stamped, directory);
        var document = new ReaProjectDocument { Timeline = portable, Workspace = Clamp(workspace, stamped.DurationUs) };
        var json = JsonSerializer.Serialize(document, Options);
        WriteAtomic(fullPath, json);
        return stamped;
    }

    public static ReaProjectLoadResult Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return Fail("invalid_path", "no path was given", path ?? string.Empty);
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath)) return Fail("not_found", "no project file at " + fullPath, fullPath);
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(fullPath));
            if (json.RootElement.ValueKind != JsonValueKind.Object) return Fail("corrupt_json", "the project file does not contain a JSON object", fullPath);
            if (!json.RootElement.TryGetProperty("format_version", out var version) || version.ValueKind != JsonValueKind.Number)
                return Fail("missing_version", "the project file has no numeric format_version", fullPath);
            if (version.GetInt32() != ReaProjectDocument.CurrentFormatVersion)
                return Fail("unsupported_version", "unsupported .reaproj format_version " + version.GetInt32(), fullPath);
            var document = JsonSerializer.Deserialize<ReaProjectDocument>(json.RootElement.GetRawText(), Options);
            if (document?.Timeline is null) return Fail("corrupt_json", "the project file has no timeline", fullPath);
            var resolved = ResolveAssets(document.Timeline, Path.GetDirectoryName(fullPath)!);
            var errors = ProjectValidator.Validate(resolved).Where(x => x.Severity == ValidationSeverity.Error).ToList();
            if (errors.Count > 0) return Fail("invalid_project", string.Join("; ", errors.Select(x => x.Message)), fullPath);
            return new ReaProjectLoadResult(true, resolved.Normalized(), Clamp(document.Workspace, resolved.DurationUs), fullPath)
            {
                Warnings = resolved.RefreshAvailability(),
            };
        }
        catch (JsonException ex) { return Fail("corrupt_json", "the project file is not valid JSON: " + ex.Message, fullPath); }
        catch (IOException ex) { return Fail("io_error", "could not read " + fullPath + ": " + ex.Message, fullPath); }
    }

    public static string ToStoredAssetPath(string projectDirectory, string assetPath)
    {
        var fullAsset = Path.GetFullPath(assetPath);
        var relative = Path.GetRelativePath(projectDirectory, fullAsset);
        return Path.IsPathRooted(relative) ? fullAsset : relative;
    }

    public static string ResolveAssetPath(string projectDirectory, string storedPath) =>
        Path.GetFullPath(Path.IsPathRooted(storedPath) ? storedPath : Path.Combine(projectDirectory, storedPath));

    private static ProjectFile MakePortable(ProjectFile project, string directory)
    {
        return WithAssets(project, project.Assets.Select(asset => new MediaAsset
        {
            Id = asset.Id, Path = ToStoredAssetPath(directory, asset.Path), SizeBytes = asset.SizeBytes, MtimeTicks = asset.MtimeTicks,
            DurationUs = asset.DurationUs, Width = asset.Width, Height = asset.Height, FpsNum = asset.FpsNum, FpsDen = asset.FpsDen,
            HasAudio = asset.HasAudio, AudioSampleRate = asset.AudioSampleRate, AudioChannels = asset.AudioChannels,
        }).ToList());
    }

    private static ProjectFile ResolveAssets(ProjectFile project, string directory)
    {
        return WithAssets(project, project.Assets.Select(asset => new MediaAsset
        {
            Id = asset.Id, Path = ResolveAssetPath(directory, asset.Path), SizeBytes = asset.SizeBytes, MtimeTicks = asset.MtimeTicks,
            DurationUs = asset.DurationUs, Width = asset.Width, Height = asset.Height, FpsNum = asset.FpsNum, FpsDen = asset.FpsDen,
            HasAudio = asset.HasAudio, AudioSampleRate = asset.AudioSampleRate, AudioChannels = asset.AudioChannels,
        }).ToList());
    }

    private static ProjectFile WithAssets(ProjectFile project, List<MediaAsset> assets) => new()
    {
        SchemaVersion = project.SchemaVersion,
        Id = project.Id,
        Name = project.Name,
        CreatedUtcUs = project.CreatedUtcUs,
        ModifiedUtcUs = project.ModifiedUtcUs,
        Canvas = project.Canvas with { },
        Assets = assets,
        Tracks = project.Tracks.Select(track => track.Clone()).ToList(),
    };

    private static WorkspaceState Clamp(WorkspaceState? state, long duration) => new()
    {
        PlayheadUs = Math.Clamp(state?.PlayheadUs ?? 0, 0, Math.Max(0, duration)),
        PixelsPerSecond = TimelineMath.ClampPixelsPerSecond(state?.PixelsPerSecond ?? 100),
        ScrollUs = Math.Max(0, state?.ScrollUs ?? 0),
    };

    private static void WriteAtomic(string path, string json)
    {
        var directory = Path.GetDirectoryName(path)!;
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            Directory.CreateDirectory(directory);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = new UTF8Encoding(false).GetBytes(json);
                stream.Write(bytes); stream.Flush(true);
            }
            if (File.Exists(path)) File.Copy(path, path + ".bak", true);
            File.Move(temp, path, true);
        }
        catch (Exception ex)
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw new ProjectFormatException("io_error", "could not write " + path + ": " + ex.Message, ex);
        }
    }

    private static ReaProjectLoadResult Fail(string code, string message, string path) => new(false, null, null, path, code, message);
}
