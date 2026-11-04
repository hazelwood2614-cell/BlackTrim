using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace ReaVideoTrim.Timeline;

/// <summary>
/// Measures the engine at the sizes the mission asks about (1 000 and 10 000 clips). It reports what
/// was measured rather than asserting a speed: the point is to know whether an operation is usable,
/// not to enforce a number that will drift with the machine.
///
/// Every measurement is a single observed run of that operation on a document of the stated size;
/// the timings include validation and cloning, because that is what an edit actually costs.
/// </summary>
internal static class TimelineBenchmark
{
    private sealed record Row(
        int Clips,
        int Tracks,
        double ValidateMs,
        double NormalizeMs,
        double SerializeMs,
        double SaveMs,
        double LoadMs,
        double MoveMs,
        double UndoMs,
        double RedoMs,
        double DeleteMs,
        long DocumentBytes,
        double PeakWorkingSetMb,
        double ManagedHeapMb);

    public static int Run(Action<string> log, string? reportPath, int? onlyClips)
    {
        var sizes = onlyClips is > 0 ? new[] { onlyClips.Value } : new[] { 1000, 10000 };
        var rows = new List<Row>();

        // Warm-up: JIT, first-use reflection and file-cache costs would otherwise land entirely in
        // the first reported row and make it look slower than the engine is.
        Measure(Math.Min(200, sizes[0]), _ => { });

        foreach (var clips in sizes)
        {
            log($"-- {clips} clips -------------------------------------------------");
            var row = Measure(clips, log);
            rows.Add(row);

            log(string.Format(CultureInfo.InvariantCulture,
                "   validate {0:0.0} ms | normalize {1:0.0} ms | serialize {2:0.0} ms | save {3:0.0} ms | load {4:0.0} ms",
                row.ValidateMs, row.NormalizeMs, row.SerializeMs, row.SaveMs, row.LoadMs));
            log(string.Format(CultureInfo.InvariantCulture,
                "   move {0:0.0} ms | undo {1:0.0} ms | redo {2:0.0} ms | delete {3:0.0} ms | doc {4:0.0} KB",
                row.MoveMs, row.UndoMs, row.RedoMs, row.DeleteMs, row.DocumentBytes / 1024.0));
            log(string.Format(CultureInfo.InvariantCulture,
                "   peak working set {0:0.0} MB | managed heap {1:0.0} MB",
                row.PeakWorkingSetMb, row.ManagedHeapMb));
        }

        var payload = new
        {
            mission = "mission002-milestoneB-benchmark",
            generated = DateTimeOffset.Now,
            machine = Environment.MachineName,
            runtime = Environment.Version.ToString(),
            rows = rows.Select(r => new
            {
                clips = r.Clips,
                tracks = r.Tracks,
                validate_ms = Math.Round(r.ValidateMs, 2),
                normalize_ms = Math.Round(r.NormalizeMs, 2),
                serialize_ms = Math.Round(r.SerializeMs, 2),
                save_ms = Math.Round(r.SaveMs, 2),
                load_ms = Math.Round(r.LoadMs, 2),
                move_ms = Math.Round(r.MoveMs, 2),
                undo_ms = Math.Round(r.UndoMs, 2),
                redo_ms = Math.Round(r.RedoMs, 2),
                delete_ms = Math.Round(r.DeleteMs, 2),
                document_bytes = r.DocumentBytes,
                peak_working_set_mb = Math.Round(r.PeakWorkingSetMb, 1),
                managed_heap_mb = Math.Round(r.ManagedHeapMb, 1),
            }).ToList(),
        };

        var json = JsonSerializer.Serialize(payload, JsonOpts.Instance);
        log(string.Empty);
        log(json);

        if (!string.IsNullOrWhiteSpace(reportPath))
        {
            var full = Path.GetFullPath(reportPath);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, json, new System.Text.UTF8Encoding(false));
            log("report: " + full);
        }

        return 0;
    }

    private static Row Measure(int clipCount, Action<string> log)
    {
        var tracks = Math.Max(1, Math.Min(10, clipCount / 100));
        var clipsPerTrack = clipCount / tracks;
        var spacingUs = 1_000_000L;
        var clipDurationUs = 500_000L;

        var project = BuildProject(tracks, clipsPerTrack, spacingUs, clipDurationUs);
        var total = project.AllClips.Count();
        var peak = 0.0;

        var sw = Stopwatch.StartNew();
        var errors = ProjectValidator.Validate(project).Count(i => i.Severity == ValidationSeverity.Error);
        sw.Stop();
        var validateMs = sw.Elapsed.TotalMilliseconds;
        if (errors != 0)
        {
            log($"   WARNING: the {total}-clip document has {errors} validation error(s)");
        }

        sw.Restart();
        var normalized = project.Normalized();
        sw.Stop();
        var normalizeMs = sw.Elapsed.TotalMilliseconds;

        sw.Restart();
        var json = ProjectStore.Serialize(normalized);
        sw.Stop();
        var serializeMs = sw.Elapsed.TotalMilliseconds;

        var path = Path.Combine(Path.GetTempPath(), $"rea-bench-{clipCount}-{Guid.NewGuid():N}.reatl");
        sw.Restart();
        ProjectStore.Save(normalized, path);
        sw.Stop();
        var saveMs = sw.Elapsed.TotalMilliseconds;

        sw.Restart();
        var load = ProjectStore.Load(path);
        sw.Stop();
        var loadMs = sw.Elapsed.TotalMilliseconds;
        if (!load.Ok || load.Project is null)
        {
            log($"   WARNING: the {total}-clip document failed to load: {load.ErrorCode} {load.Message}");
        }

        var loaded = load.Project ?? normalized;
        var session = new TimelineSession(loaded, historyLimit: 100);
        var victim = loaded.AllClips.OrderBy(c => c.TimelineStartUs).ElementAt(loaded.AllClips.Count() / 2).Id;
        var emptyStart = loaded.DurationUs + 10_000_000;

        sw.Restart();
        var move = session.Apply("move", p => TimelineEditor.MoveClip(p, victim, emptyStart));
        sw.Stop();
        var moveMs = sw.Elapsed.TotalMilliseconds;
        if (!move.Ok)
        {
            log($"   WARNING: the benchmark move was refused: {move.Error?.Code} {move.Error?.Message}");
        }

        sw.Restart();
        var undone = session.Undo(out _);
        sw.Stop();
        var undoMs = sw.Elapsed.TotalMilliseconds;

        sw.Restart();
        var redone = session.Redo(out _);
        sw.Stop();
        var redoMs = sw.Elapsed.TotalMilliseconds;

        sw.Restart();
        var deleted = session.Apply("delete", p => TimelineEditor.DeleteClip(p, victim));
        sw.Stop();
        var deleteMs = sw.Elapsed.TotalMilliseconds;

        if (!undone || !redone || !deleted.Ok)
        {
            log("   WARNING: undo/redo/delete did not complete as expected");
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        peak = Process.GetCurrentProcess().PeakWorkingSet64 / (1024.0 * 1024.0);
        var managed = GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0);

        try
        {
            File.Delete(path);
            File.Delete(path + ".bak");
        }
        catch
        {
            // Benchmark leftovers in TEMP are harmless.
        }

        return new Row(total, tracks, validateMs, normalizeMs, serializeMs, saveMs, loadMs,
            moveMs, undoMs, redoMs, deleteMs, json.Length, peak, managed);
    }

    /// <summary>Builds the document directly: timing individual AddClip calls would measure the
    /// per-edit clone instead of document creation.</summary>
    private static ProjectFile BuildProject(int tracks, int clipsPerTrack, long spacingUs, long clipDurationUs)
    {
        var project = new ProjectFile
        {
            SchemaVersion = ProjectFile.CurrentSchemaVersion,
            Id = "benchmark",
            Name = "benchmark",
            CreatedUtcUs = ProjectFile.NowUtcUs,
            ModifiedUtcUs = ProjectFile.NowUtcUs,
            Canvas = new CanvasSpec { Width = 1920, Height = 1080, FpsNum = 30, FpsDen = 1 },
            Assets = new List<MediaAsset>
            {
                new()
                {
                    Id = "a1", Path = @"C:\bench\a1.mp4", DurationUs = 600_000_000, Width = 1920, Height = 1080,
                    FpsNum = 30, FpsDen = 1, HasAudio = true, AudioSampleRate = 48000, AudioChannels = 2,
                },
            },
            Tracks = new List<Track>(),
        };

        for (var t = 0; t < tracks; t++)
        {
            var clips = new List<TimelineClip>(clipsPerTrack);
            for (var i = 0; i < clipsPerTrack; i++)
            {
                var start = i * spacingUs + t * 200_000L;
                clips.Add(new TimelineClip
                {
                    Id = $"t{t}c{i}",
                    TrackId = $"t{t}",
                    AssetId = "a1",
                    Name = $"clip {i}",
                    TimelineStartUs = start,
                    SourceInUs = 0,
                    SourceDurationUs = clipDurationUs,
                });
            }

            project.Tracks.Add(new Track { Id = $"t{t}", Name = $"V{t + 1}", Kind = "video", Index = t, Clips = clips });
        }

        return project;
    }
}
