using System.Text;
using System.Text.Json;

namespace ReaVideoTrim.Timeline;

/// <summary>A save or load that could not be completed, with a code the caller can branch on.</summary>
public sealed class ProjectFormatException : Exception
{
    public ProjectFormatException(string code, string message, Exception? inner = null) : base(message, inner)
    {
        Code = code;
    }

    public string Code { get; }
}

public sealed class ProjectLoadResult
{
    public bool Ok { get; private init; }

    public ProjectFile? Project { get; private init; }

    public string? ErrorCode { get; private init; }

    public string? Message { get; private init; }

    /// <summary>Non-fatal issues: offline media, changed files, unknown-but-ignored fields.</summary>
    public List<ValidationIssue> Warnings { get; private init; } = new();

    public string Path { get; private init; } = string.Empty;

    public static ProjectLoadResult Success(ProjectFile project, List<ValidationIssue> warnings, string path) =>
        new() { Ok = true, Project = project, Warnings = warnings, Path = path };

    public static ProjectLoadResult Failure(string code, string message, string path) =>
        new() { Ok = false, ErrorCode = code, Message = message, Path = path };
}

/// <summary>
/// Reading and writing .reatl documents.
///
/// Saving is atomic: the document is written to a sibling temporary file, flushed, and only then
/// moved over the target, with the previous version kept as .bak. A save that fails at any point
/// therefore leaves the existing project untouched - the alternative (writing in place) turns a
/// full disk or a crash into a destroyed file, which is unacceptable for the user's only copy.
/// </summary>
public static class ProjectStore
{
    public const string Extension = ".reatl";

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    /// <summary>
    /// Test seam: invoked with the temporary path after it has been fully written but before it is
    /// moved into place, so a test can prove the destination survives a failed save. Never set in
    /// normal operation.
    /// </summary>
    internal static Action<string>? BeforeCommitForTests { get; set; }

    /// <summary>
    /// Serializes without validation, so a test can feed the loader a document that breaks an
    /// invariant. Production code must use <see cref="Save"/>, which refuses to write one.
    /// </summary>
    internal static string SerializeUncheckedForTests(ProjectFile project)
    {
        var copy = project.Clone();
        copy.Normalize();
        return JsonSerializer.Serialize(copy, Options);
    }

    public static string Serialize(ProjectFile project)
    {
        ArgumentNullException.ThrowIfNull(project);
        // Normalize a copy: serializing must not reorder the caller's document behind its back.
        var copy = project.Clone();
        copy.Normalize();
        return JsonSerializer.Serialize(copy, Options);
    }

    /// <summary>
    /// Parses a document and validates it. Throws <see cref="ProjectFormatException"/> for corrupt
    /// JSON, a missing or newer schema version, or a document that breaks an invariant.
    /// </summary>
    public static ProjectFile Deserialize(string json)
    {
        ProjectFile? parsed;
        bool hasVersion;
        int declaredVersion;

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new ProjectFormatException("corrupt_json", "the project file does not contain a JSON object");
            }

            var hasVersionProperty = document.RootElement.TryGetProperty("schema_version", out var versionElement);
            if (hasVersionProperty && versionElement.ValueKind != JsonValueKind.Number)
            {
                // A version that is present but not a number is a corrupt document, not an old one;
                // saying "no schema_version" here would send someone looking for a field that exists.
                throw new ProjectFormatException("corrupt_json",
                    $"schema_version must be a number, not {versionElement.ValueKind.ToString().ToLowerInvariant()}");
            }

            hasVersion = hasVersionProperty;
            declaredVersion = hasVersion ? versionElement.GetInt32() : 0;

            if (!hasVersion)
            {
                throw new ProjectFormatException("missing_version",
                    "the project file has no schema_version, so it cannot be identified");
            }

            if (declaredVersion > ProjectFile.CurrentSchemaVersion)
            {
                throw new ProjectFormatException("unsupported_version",
                    $"the project was saved by a newer version (schema_version {declaredVersion}; this build reads " +
                    $"{ProjectFile.CurrentSchemaVersion}). Open it with that version instead of overwriting it.");
            }

            if (declaredVersion < 1)
            {
                throw new ProjectFormatException("unsupported_version",
                    $"schema_version {declaredVersion} is not a version this build can read");
            }

            parsed = JsonSerializer.Deserialize<ProjectFile>(json, Options);
        }
        catch (JsonException ex)
        {
            throw new ProjectFormatException("corrupt_json", "the project file is not valid JSON: " + ex.Message, ex);
        }
        catch (FormatException ex)
        {
            throw new ProjectFormatException("corrupt_json", "schema_version is not a number: " + ex.Message, ex);
        }

        if (parsed is null)
        {
            throw new ProjectFormatException("corrupt_json", "the project file deserialized to nothing");
        }

        if (parsed.SchemaVersion != declaredVersion)
        {
            // The document's own field wins; a mismatch here means two version fields disagree.
            throw new ProjectFormatException("corrupt_json",
                $"schema_version disagrees with itself ({declaredVersion} vs {parsed.SchemaVersion})");
        }

        var errors = ProjectValidator.Validate(parsed).Where(i => i.Severity == ValidationSeverity.Error).ToList();
        if (errors.Count > 0)
        {
            throw new ProjectFormatException("invalid_project",
                string.Join("; ", errors.Select(e => e.Message)));
        }

        parsed.Normalize();
        return parsed;
    }

    /// <summary>
    /// Validates, stamps the modification time and writes the project atomically. Returns the
    /// document as written, because the timestamp in it is new; callers should adopt that instance.
    /// </summary>
    public static ProjectFile Save(ProjectFile project, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ProjectFormatException("invalid_path", "no output path was given");
        }

        var errors = ProjectValidator.Validate(project).Where(i => i.Severity == ValidationSeverity.Error).ToList();
        if (errors.Count > 0)
        {
            throw new ProjectFormatException("invalid_project",
                "refusing to save an invalid project: " + string.Join("; ", errors.Select(e => e.Message)));
        }

        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(directory))
        {
            throw new ProjectFormatException("invalid_path", "the path has no directory: " + path);
        }

        var toWrite = project.Clone();
        toWrite.ModifiedUtcUs = Math.Max(ProjectFile.NowUtcUs, project.CreatedUtcUs);
        toWrite.Normalize();
        var json = JsonSerializer.Serialize(toWrite, Options);

        var tempPath = fullPath + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            Directory.CreateDirectory(directory);
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(json);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            BeforeCommitForTests?.Invoke(tempPath);

            if (File.Exists(fullPath))
            {
                File.Copy(fullPath, fullPath + ".bak", overwrite: true);
            }

            File.Move(tempPath, fullPath, overwrite: true);
            return toWrite;
        }
        catch (ProjectFormatException)
        {
            TryDelete(tempPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDelete(tempPath);
            throw new ProjectFormatException("io_error", $"could not write {fullPath}: {ex.Message}", ex);
        }
    }

    public static ProjectLoadResult Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return ProjectLoadResult.Failure("invalid_path", "no path was given", path ?? string.Empty);
        }

        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            return ProjectLoadResult.Failure("not_found", "no project file at " + fullPath, fullPath);
        }

        string json;
        try
        {
            json = File.ReadAllText(fullPath);
        }
        catch (Exception ex)
        {
            return ProjectLoadResult.Failure("io_error", "could not read " + fullPath + ": " + ex.Message, fullPath);
        }

        try
        {
            var project = Deserialize(json);
            var warnings = project.RefreshAvailability();
            return ProjectLoadResult.Success(project, warnings, fullPath);
        }
        catch (ProjectFormatException ex)
        {
            return ProjectLoadResult.Failure(ex.Code, ex.Message, fullPath);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // A leftover temp file is harmless; the destination was never touched.
        }
    }
}
