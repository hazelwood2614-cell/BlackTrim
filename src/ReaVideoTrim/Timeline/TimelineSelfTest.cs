using System.Globalization;
using System.Text.Json;
using ReaVideoTrim.Rendering;

namespace ReaVideoTrim.Timeline;

/// <summary>
/// The Milestone A suite. It runs inside the shipped executable (<c>--selftest</c>) against the same
/// classes the window will use, so "the tests pass" means the built code behaves, not that a copy of
/// the logic in a test project behaves.
///
/// Every check reports what was expected and what actually happened, because a bare "false" tells the
/// next person nothing.
/// </summary>
internal static class TimelineSelfTest
{
    private sealed record Check(string Id, string CaseId, string Name, string Expected, string Observed, bool Pass);

    private sealed class Case(string id, string name, Action<Ctx> run)
    {
        public string Id { get; } = id;
        public string Name { get; } = name;
        public Action<Ctx> Run { get; } = run;
    }

    private sealed class Ctx(string caseId, string workRoot)
    {
        private int _sequence;

        public List<Check> Checks { get; } = new();

        public string WorkRoot { get; } = workRoot;

        public void Assert(string name, bool pass, string expected, string observed)
        {
            _sequence++;
            Checks.Add(new Check($"{caseId}.{_sequence}", caseId, name, expected, observed, pass));
        }

        public void Equal<T>(string name, T expected, T actual) =>
            Assert(name, EqualityComparer<T>.Default.Equals(expected, actual),
                Convert.ToString(expected, CultureInfo.InvariantCulture) ?? "null",
                Convert.ToString(actual, CultureInfo.InvariantCulture) ?? "null");

        public void EqualLong(string name, long expected, long actual) =>
            Assert(name, expected == actual,
                expected.ToString(CultureInfo.InvariantCulture), actual.ToString(CultureInfo.InvariantCulture));

        public void Fail(string name, string expected, string observed) => Assert(name, false, expected, observed);

        public string Path(string fileName) => System.IO.Path.Combine(WorkRoot, fileName);
    }

    public static int Run(Action<string> log, string? reportPath, bool verbose)
    {
        var workRoot = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "rea-timeline-tests-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(workRoot);

        var cases = new List<Case>
        {
            new("A01", "create, save and load a project", CreateSaveLoad),
            new("A02", "microsecond values survive serialization exactly", ExactMicroseconds),
            new("A03", "multiple tracks and layer ordering", MultipleTracks),
            new("A04", "timeline gaps", Gaps),
            new("A05", "split preserves continuity and duration", SplitBasics),
            new("A06", "split refuses positions outside the clip", SplitBoundaries),
            new("A07", "trim in-point moves material, clamped at bounds", TrimStart),
            new("A08", "trim out-point clamps to the media", TrimEnd),
            new("A09", "move, and overlap rejection is atomic", MoveAndOverlap),
            new("A10", "cross-track move keeps clip identity", CrossTrackMove),
            new("A11", "delete clip and remove empty track", DeleteAndRemoveTrack),
            new("A12", "add clip rejects invalid input", AddClipRejections),
            new("A13", "validator reports broken relationships", ValidatorRelationships),
            new("A14", "undo and redo restore exact states", UndoRedo),
            new("A15", "a new edit clears the redo branch", RedoBranchInvalidation),
            new("A16", "failed edits never enter history", FailedEditsNotRecorded),
            new("A17", "history limit drops the oldest entries", HistoryLimit),
            new("A18", "snap tolerance is measured in pixels", SnapTolerance),
            new("A19", "snap tie-breaking is deterministic", SnapTieBreak),
            new("A20", "zoom clamps and pixel conversion round-trips", ZoomAndConversion),
            new("A21", "load rejects corrupt, unsupported and invalid files", LoadRejections),
            new("A22", "missing or changed media is a warning, not a failure", MediaAvailabilityWarnings),
            new("A23", "save is atomic and keeps a .bak", AtomicSave),
            new("A24", "serialization is deterministic", DeterministicSerialization),
            new("A25", "large timestamps survive unchanged", LargeTimestamps),
            new("A26", "zero-length, boundary and adjacency cases", EdgeCases),
            new("A27", "random edit sequences never break invariants", RandomSequences),
            new("A28", "the sample project is valid and exports its metadata", SampleProject),
            new("A29", "normalization cannot mutate live state or undo history", NormalizationPurity),
            new("A30", "clip transforms persist and feed composition", ClipTransforms),
            new("A31", "multi-clip selection has stable toggle and range semantics", MultiClipSelection),
            new("A32", "group moves preserve offsets and reject invalid placement atomically", GroupMove),
            new("A33", "multi-track split is atomic and has one undo entry", MultiTrackSplit),
            new("A34", "clip speed persists, remaps timeline time, and feeds FFmpeg", ClipSpeedRemapping),
            new("A35", "clip audio gain, pan, and fades persist and feed FFmpeg", ClipAudioControls),
            new("A36", "production export profiles, hardware fallback, and cancellation are deterministic", ProductionExportEngine),
            new("A37", "portable .reaproj projects persist workspace state and reject bad files", PortableProjectSerialization),
        };

        var checks = new List<Check>();
        foreach (var testCase in cases)
        {
            var ctx = new Ctx(testCase.Id, workRoot);
            try
            {
                testCase.Run(ctx);
                if (ctx.Checks.Count == 0)
                {
                    ctx.Fail("case produced no checks", "at least one check", "none");
                }
            }
            catch (Exception ex)
            {
                ctx.Fail("case threw", "no exception", ex.GetType().Name + ": " + ex.Message);
            }

            foreach (var check in ctx.Checks)
            {
                checks.Add(check);
                if (check.Pass)
                {
                    log($"[PASS] {check.Id}  {check.Name}");
                }
                else
                {
                    log($"[FAIL] {check.Id}  {check.Name}");
                    log($"        expected: {check.Expected}");
                    log($"        observed: {check.Observed}");
                }

                if (verbose && check.Pass)
                {
                    log($"        {check.Observed}");
                }
            }
        }

        // A failed case must not leave its scratch files behind for the next run to trip over.
        try
        {
            Directory.Delete(workRoot, recursive: true);
        }
        catch
        {
            // Leaving a temp directory behind is not a test failure.
        }

        var passed = checks.Count(c => c.Pass);
        var failed = checks.Count - passed;
        var result = failed == 0 ? "PASS" : "FAIL";

        log(string.Empty);
        log("==================================================================");
        log($"Milestone A - timeline core ({checks.Count} checks)");
        log($"checks passed : {passed}");
        log($"checks failed : {failed}");
        log($"result        : {result}");
        log("==================================================================");

        if (!string.IsNullOrWhiteSpace(reportPath))
        {
            var payload = new
            {
                mission = "mission002-milestoneA",
                generated = DateTimeOffset.Now,
                result,
                passed,
                failed,
                app = "ReaVideoTrim --selftest",
                checks = checks.Select(c => new
                {
                    id = c.Id,
                    case_id = c.CaseId,
                    name = c.Name,
                    expected = c.Expected,
                    observed = c.Observed,
                    pass = c.Pass,
                }).ToList(),
            };

            var json = JsonSerializer.Serialize(payload, JsonOpts.Instance);
            var full = System.IO.Path.GetFullPath(reportPath);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            File.WriteAllText(full, json, new System.Text.UTF8Encoding(false));
            log("report: " + full);
        }

        return failed == 0 ? 0 : 3;
    }

    // ------------------------------------------------------------------ fixtures

    private static MediaAsset SyntheticAsset(string id, long durationUs, string? path = null) => new()
    {
        Id = id,
        Path = path ?? System.IO.Path.Combine(System.IO.Path.GetTempPath(), id + "-not-present.mp4"),
        SizeBytes = 0,
        MtimeTicks = 0,
        DurationUs = durationUs,
        Width = 1280,
        Height = 720,
        FpsNum = 30,
        FpsDen = 1,
        HasAudio = true,
        AudioSampleRate = 48000,
        AudioChannels = 2,
    };

    private static ProjectFile BaseProject(string name = "unit test")
    {
        return new ProjectFile
        {
            SchemaVersion = ProjectFile.CurrentSchemaVersion,
            Id = "project-1",
            Name = name,
            CreatedUtcUs = 1_700_000_000_000_000,
            ModifiedUtcUs = 1_700_000_000_000_000,
            Canvas = new CanvasSpec { Width = 1920, Height = 1080, FpsNum = 30, FpsDen = 1 },
            Assets = new List<MediaAsset> { SyntheticAsset("a1", 20_000_000), SyntheticAsset("a2", 30_000_000) },
            Tracks = new List<Track>(),
        };
    }

    private static ProjectFile Must(EditResult result)
    {
        if (!result.Ok || result.Project is null)
        {
            throw new InvalidOperationException(
                $"edit failed: {result.Error?.Code} {result.Error?.Message}");
        }

        return result.Project;
    }

    private static ProjectFile TwoTrackProject()
    {
        var project = BaseProject();
        project = Must(TimelineEditor.AddTrack(project, new Track { Id = "t1", Name = "V1", Kind = "video", Index = 0 }));
        project = Must(TimelineEditor.AddTrack(project, new Track { Id = "t2", Name = "V2", Kind = "video", Index = 1 }));
        return project;
    }

    private static TimelineClip Clip(string id, string trackId, string assetId, long startUs, long inUs, long durationUs) => new()
    {
        Id = id,
        TrackId = trackId,
        AssetId = assetId,
        Name = id,
        TimelineStartUs = startUs,
        SourceInUs = inUs,
        SourceDurationUs = durationUs,
    };

    private static int CountErrors(ProjectFile project) =>
        ProjectValidator.Validate(project).Count(i => i.Severity == ValidationSeverity.Error);

    // ------------------------------------------------------------------ cases

    private static void CreateSaveLoad(Ctx t)
    {
        var project = TwoTrackProject();
        project = Must(TimelineEditor.AddClip(project, Clip("c1", "t1", "a1", 0, 1_000_000, 4_000_000)));
        project = Must(TimelineEditor.AddClip(project, Clip("c2", "t1", "a1", 6_500_000, 8_000_000, 3_000_000)));
        project = Must(TimelineEditor.AddClip(project, Clip("c3", "t2", "a2", 2_000_000, 500_000, 2_000_000)));

        t.Equal("clip count", 3, project.AllClips.Count());
        t.EqualLong("sequence duration", 9_500_000, project.DurationUs);

        var path = t.Path("roundtrip.reatl");
        var saved = ProjectStore.Save(project, path);
        t.Assert("file exists", File.Exists(path), "a .reatl file on disk", path);

        var load = ProjectStore.Load(path);
        t.Assert("load succeeds", load.Ok, "ok", load.ErrorCode + " " + load.Message);
        if (!load.Ok || load.Project is null)
        {
            return;
        }

        t.Equal("serialization is identical after load",
            ProjectStore.Serialize(saved), ProjectStore.Serialize(load.Project));
        t.EqualLong("loaded duration", 9_500_000, load.Project.DurationUs);
        t.Equal("no validation errors", 0, CountErrors(load.Project));
        t.Equal("asset availability is reported", MediaAvailability.Missing,
            load.Project.Assets[0].Availability);
    }

    private static void ExactMicroseconds(Ctx t)
    {
        var project = TwoTrackProject();
        project = Must(TimelineEditor.AddClip(project,
            Clip("c1", "t1", "a1", 1_234_567, 3_456_789, 2_345_678)));

        var path = t.Path("exact.reatl");
        ProjectStore.Save(project, path);
        var json = File.ReadAllText(path);

        var loaded = ProjectStore.Load(path);
        var clip = loaded.Project?.FindClip("c1")?.Clip;
        t.Assert("clip loaded", clip is not null, "clip c1", "missing");
        if (clip is null)
        {
            return;
        }

        t.EqualLong("timeline_start_us", 1_234_567, clip.TimelineStartUs);
        t.EqualLong("source_in_us", 3_456_789, clip.SourceInUs);
        t.EqualLong("source_duration_us", 2_345_678, clip.SourceDurationUs);
        t.Assert("values appear verbatim in the file",
            json.Contains("1234567", StringComparison.Ordinal)
            && json.Contains("3456789", StringComparison.Ordinal)
            && json.Contains("2345678", StringComparison.Ordinal),
            "the three exact integers in the JSON text",
            "one or more were rewritten");
    }

    private static void MultipleTracks(Ctx t)
    {
        // Layer indices are the document's ordering contract; every change renumbers 0..n-1.

        var project = TwoTrackProject();
        project = Must(TimelineEditor.AddTrack(project, new Track { Id = "t3", Name = "V3", Kind = "video", Index = 2 }));

        t.Equal("track count", 3, project.Tracks.Count);
        t.Equal("layer order", "t1,t2,t3", string.Join(",", project.Tracks.Select(x => x.Id)));
        t.Equal("contiguous layers", "0,1,2", string.Join(",", project.Tracks.Select(x => x.Index)));

        var reordered = Must(TimelineEditor.ReorderTrack(project, "t3", 0));
        t.Equal("moved to the bottom", "t3,t1,t2", string.Join(",", reordered.Tracks.Select(x => x.Id)));
        t.Equal("layers renumbered", "0,1,2", string.Join(",", reordered.Tracks.Select(x => x.Index)));

        var invalid = TimelineEditor.ReorderTrack(project, "t1", 9);
        t.Assert("out-of-range layer rejected", !invalid.Ok && invalid.Error?.Code == "invalid_value",
            "invalid_value", invalid.Error?.Code ?? "ok");
    }

    private static void Gaps(Ctx t)
    {
        var project = TwoTrackProject();
        project = Must(TimelineEditor.AddClip(project, Clip("c1", "t1", "a1", 0, 0, 2_000_000)));
        project = Must(TimelineEditor.AddClip(project, Clip("c2", "t1", "a1", 5_000_000, 0, 2_000_000)));

        var ordered = project.Tracks[0].Clips.OrderBy(c => c.TimelineStartUs).ToList();
        t.EqualLong("sequence duration is the last end", 7_000_000, project.DurationUs);
        t.EqualLong("gap between the clips", 3_000_000, ordered[1].TimelineStartUs - ordered[0].TimelineEndUs);
        t.Equal("a gap is not an error", 0, CountErrors(project));
    }

    private static void SplitBasics(Ctx t)
    {
        var project = TwoTrackProject();
        project = Must(TimelineEditor.AddClip(project, Clip("c1", "t1", "a1", 2_000_000, 5_000_000, 5_000_000)));
        var before = project.DurationUs;

        var split = TimelineEditor.SplitClip(project, "c1", 5_000_000, "c1b");
        project = Must(split);
        var head = project.FindClip("c1")!.Value.Clip;
        var tail = project.FindClip("c1b")!.Value.Clip;

        t.Equal("created clip id is reported", "c1b", split.CreatedClipId);
        t.EqualLong("head keeps the original in-point", 5_000_000, head.SourceInUs);
        t.EqualLong("head ends at the cut", 3_000_000, head.SourceDurationUs);
        t.EqualLong("tail starts at the cut", 5_000_000, tail.TimelineStartUs);
        t.EqualLong("tail in-point continues the source", 8_000_000, tail.SourceInUs);
        t.EqualLong("tail duration", 2_000_000, tail.SourceDurationUs);
        t.EqualLong("total duration unchanged", before, project.DurationUs);
        t.Equal("two clips on the track", 2, project.Tracks[0].Clips.Count);
        t.Equal("still valid", 0, CountErrors(project));

        // Splitting twice must keep source continuity across all three pieces.
        var twice = Must(TimelineEditor.SplitClip(project, "c1b", 6_000_000, "c1c"));
        var pieces = twice.Tracks[0].Clips.OrderBy(c => c.TimelineStartUs).ToList();
        t.Equal("three pieces", 3, pieces.Count);
        t.Equal("source in-points continue", "5000000,8000000,9000000",
            string.Join(",", pieces.Select(p => p.SourceInUs)));
        t.Equal("durations add up", "3000000,1000000,1000000",
            string.Join(",", pieces.Select(p => p.SourceDurationUs)));
        t.EqualLong("duration still unchanged", before, twice.DurationUs);
    }

    private static void SplitBoundaries(Ctx t)
    {
        var project = TwoTrackProject();
        project = Must(TimelineEditor.AddClip(project, Clip("c1", "t1", "a1", 2_000_000, 0, 5_000_000)));
        var snapshot = ProjectStore.Serialize(project);

        var atStart = TimelineEditor.SplitClip(project, "c1", 2_000_000, "x1");
        t.Assert("split at the clip start rejected",
            !atStart.Ok && atStart.Error?.Code == "split_outside_clip", "split_outside_clip", atStart.Error?.Code ?? "ok");

        var atEnd = TimelineEditor.SplitClip(project, "c1", 7_000_000, "x2");
        t.Assert("split at the clip end rejected",
            !atEnd.Ok && atEnd.Error?.Code == "split_outside_clip", "split_outside_clip", atEnd.Error?.Code ?? "ok");

        var outside = TimelineEditor.SplitClip(project, "c1", 99_000_000, "x3");
        t.Assert("split far outside rejected",
            !outside.Ok && outside.Error?.Code == "split_outside_clip", "split_outside_clip", outside.Error?.Code ?? "ok");

        var missing = TimelineEditor.SplitClip(project, "nope", 3_000_000, "x4");
        t.Assert("unknown clip rejected",
            !missing.Ok && missing.Error?.Code == "clip_not_found", "clip_not_found", missing.Error?.Code ?? "ok");

        t.Equal("refused splits changed nothing", snapshot, ProjectStore.Serialize(project));
    }

    private static void TrimStart(Ctx t)
    {
        var project = TwoTrackProject();
        project = Must(TimelineEditor.AddClip(project, Clip("c1", "t1", "a1", 2_000_000, 5_000_000, 4_000_000)));

        var trimmed = Must(TimelineEditor.TrimClipStart(project, "c1", 6_000_000));
        var clip = trimmed.FindClip("c1")!.Value.Clip;
        t.EqualLong("in-point", 6_000_000, clip.SourceInUs);
        t.EqualLong("start moves with the material", 3_000_000, clip.TimelineStartUs);
        t.EqualLong("duration shrinks", 3_000_000, clip.SourceDurationUs);

        var extended = Must(TimelineEditor.TrimClipStart(project, "c1", 0));
        var back = extended.FindClip("c1")!.Value.Clip;
        t.EqualLong("extending stops at timeline zero", 3_000_000, back.SourceInUs);
        t.EqualLong("and at the start of the timeline", 0, back.TimelineStartUs);
        t.EqualLong("duration grows by the same amount", 6_000_000, back.SourceDurationUs);

        var pastEnd = Must(TimelineEditor.TrimClipStart(project, "c1", 99_000_000));
        t.EqualLong("trimming past the end leaves one microsecond",
            1, pastEnd.FindClip("c1")!.Value.Clip.SourceDurationUs);
        t.Equal("still valid", 0, CountErrors(pastEnd));
    }

    private static void TrimEnd(Ctx t)
    {
        var project = TwoTrackProject();
        project = Must(TimelineEditor.AddClip(project, Clip("c1", "t1", "a1", 0, 5_000_000, 4_000_000)));

        var longer = Must(TimelineEditor.TrimClipEnd(project, "c1", 15_000_000));
        t.EqualLong("out-point honoured inside the media",
            10_000_000, longer.FindClip("c1")!.Value.Clip.SourceDurationUs);

        var clamped = Must(TimelineEditor.TrimClipEnd(project, "c1", 999_000_000));
        t.EqualLong("out-point clamped to the media length",
            15_000_000, clamped.FindClip("c1")!.Value.Clip.SourceDurationUs);

        var collapsed = Must(TimelineEditor.TrimClipEnd(project, "c1", 0));
        t.EqualLong("out-point cannot pass the in-point",
            1, collapsed.FindClip("c1")!.Value.Clip.SourceDurationUs);

        var unknown = TimelineEditor.TrimClipEnd(project, "nope", 1_000_000);
        t.Assert("unknown clip rejected", !unknown.Ok && unknown.Error?.Code == "clip_not_found",
            "clip_not_found", unknown.Error?.Code ?? "ok");
    }

    private static void MoveAndOverlap(Ctx t)
    {
        var project = TwoTrackProject();
        project = Must(TimelineEditor.AddClip(project, Clip("c1", "t1", "a1", 0, 0, 3_000_000)));
        project = Must(TimelineEditor.AddClip(project, Clip("c2", "t1", "a1", 5_000_000, 0, 2_000_000)));
        var snapshot = ProjectStore.Serialize(project);

        var overlapped = TimelineEditor.MoveClip(project, "c2", 1_000_000);
        t.Assert("overlap rejected", !overlapped.Ok && overlapped.Error?.Code == "overlapping_clips",
            "overlapping_clips", overlapped.Error?.Code ?? "ok");
        t.Assert("rejection names the clips",
            overlapped.Error?.Message.Contains("c1", StringComparison.Ordinal) == true,
            "a message naming c1 and c2", overlapped.Error?.Message ?? "none");
        t.Equal("refused move changed nothing", snapshot, ProjectStore.Serialize(project));

        var moved = Must(TimelineEditor.MoveClip(project, "c2", 9_000_000));
        t.EqualLong("moved start", 9_000_000, moved.FindClip("c2")!.Value.Clip.TimelineStartUs);
        t.EqualLong("duration follows the last clip", 11_000_000, moved.DurationUs);

        var negative = TimelineEditor.MoveClip(project, "c1", -1);
        t.Assert("negative start rejected", !negative.Ok && negative.Error?.Code == "negative_timeline_start",
            "negative_timeline_start", negative.Error?.Code ?? "ok");
    }

    private static void MultiClipSelection(Ctx t)
    {
        var selection = new TimelineSelection();
        t.Assert("single selection establishes primary", selection.SelectSingle("c2") && selection.PrimaryId == "c2",
            "primary c2", selection.PrimaryId ?? "none");
        t.Assert("ctrl toggle adds a second clip", selection.Toggle("c4") && selection.ClipIds.ToHashSet().SetEquals(new[] { "c2", "c4" }),
            "c2,c4", string.Join(",", selection.ClipIds.OrderBy(id => id)));
        t.Assert("ctrl toggle removes the primary", selection.Toggle("c4") && selection.ClipIds.ToHashSet().SetEquals(new[] { "c2" }) && selection.PrimaryId == "c2",
            "c2 remains primary", (selection.PrimaryId ?? "none") + ":" + string.Join(",", selection.ClipIds));
        t.Assert("shift range selects display order", selection.SelectRange(new[] { "c1", "c2", "c3", "c4" }, "c4") &&
            selection.ClipIds.ToHashSet().SetEquals(new[] { "c2", "c3", "c4" }), "c2,c3,c4", string.Join(",", selection.ClipIds.OrderBy(id => id)));

        var project = TwoTrackProject();
        project = Must(TimelineEditor.AddClip(project, Clip("c2", "t1", "a1", 0, 0, 1_000_000)));
        t.Assert("selection prunes deleted clips", selection.Prune(project) && selection.ClipIds.ToHashSet().SetEquals(new[] { "c2" }),
            "c2", string.Join(",", selection.ClipIds));
    }

    private static void GroupMove(Ctx t)
    {
        var project = TwoTrackProject();
        project = Must(TimelineEditor.AddClip(project, Clip("a", "t1", "a1", 1_000_000, 0, 1_000_000)));
        project = Must(TimelineEditor.AddClip(project, Clip("b", "t2", "a2", 3_000_000, 0, 2_000_000)));
        project = Must(TimelineEditor.AddClip(project, Clip("blocker", "t1", "a1", 4_000_000, 0, 1_000_000)));
        var moved = Must(TimelineEditor.MoveClips(project, new[] { "a", "b" }, 4_000_000));
        t.EqualLong("group applies one timeline delta to first clip", 5_000_000, moved.FindClip("a")!.Value.Clip.TimelineStartUs);
        t.EqualLong("group preserves relative offset", 7_000_000, moved.FindClip("b")!.Value.Clip.TimelineStartUs);
        t.Equal("group preserves source tracks", "t1,t2", moved.FindClip("a")!.Value.Clip.TrackId + "," + moved.FindClip("b")!.Value.Clip.TrackId);

        var shifted = Must(TimelineEditor.MoveClips(project, new[] { "a" }, 4_000_000, 1));
        t.Equal("vertical group move changes target track", "t2", shifted.FindClip("a")!.Value.Clip.TrackId);
        t.EqualLong("vertical group move preserves time delta", 5_000_000, shifted.FindClip("a")!.Value.Clip.TimelineStartUs);

        var snapshot = ProjectStore.Serialize(project);
        var collision = TimelineEditor.MoveClips(project, new[] { "a", "b" }, 3_000_000);
        t.Assert("group collision is rejected", !collision.Ok && collision.Error?.Code == "overlapping_clips",
            "overlapping_clips", collision.Error?.Code ?? "ok");
        t.Equal("group collision leaves source untouched", snapshot, ProjectStore.Serialize(project));

        var negative = TimelineEditor.MoveClips(project, new[] { "a", "b" }, -2_000_000);
        t.Assert("group cannot cross timeline zero", !negative.Ok && negative.Error?.Code == "negative_timeline_start",
            "negative_timeline_start", negative.Error?.Code ?? "ok");
        var outside = TimelineEditor.MoveClips(project, new[] { "a" }, 0, -1);
        t.Assert("group cannot leave available tracks", !outside.Ok && outside.Error?.Code == "track_out_of_range",
            "track_out_of_range", outside.Error?.Code ?? "ok");
    }

    private static void MultiTrackSplit(Ctx t)
    {
        var project = TwoTrackProject();
        project = Must(TimelineEditor.AddClip(project, Clip("a", "t1", "a1", 0, 100_000, 5_000_000)));
        project = Must(TimelineEditor.AddClip(project, Clip("b", "t2", "a2", 1_000_000, 200_000, 5_000_000)));
        project = Must(TimelineEditor.AddClip(project, Clip("outside", "t1", "a1", 8_000_000, 0, 1_000_000)));
        var session = new TimelineSession(project);
        var split = session.Apply("Split selected clips", p => TimelineEditor.SplitClipsAt(p, new[] { "a", "b", "outside" }, 3_000_000));
        t.Assert("two intersecting selected clips split", split.Ok && split.CreatedClipIds.Count == 2,
            "2 tails", split.CreatedClipIds.Count.ToString(CultureInfo.InvariantCulture));
        t.Equal("one history entry records the group split", 1, session.History.UndoDepth);
        t.Equal("each affected track gains one tail while outside clips remain", "3,2", session.Project.FindTrack("t1")!.Clips.Count + "," + session.Project.FindTrack("t2")!.Clips.Count);
        t.EqualLong("first head ends at playhead", 3_000_000, session.Project.FindClip("a")!.Value.Clip.TimelineEndUs);
        t.EqualLong("second tail starts at playhead", 3_000_000, session.Project.FindClip(split.CreatedClipIds[1])!.Value.Clip.TimelineStartUs);
        t.Equal("unselected/outside clip remains whole", 1_000_000, session.Project.FindClip("outside")!.Value.Clip.SourceDurationUs);

        var frameAligned = TimelineEditor.SplitClipsAt(project, new[] { "a" }, 3_012_000);
        t.EqualLong("split rounds playhead to exact output frame", 3_000_000,
            frameAligned.Project!.FindClip("a")!.Value.Clip.TimelineEndUs);

        var undone = session.Undo(out _);
        t.Assert("one undo reverses all splits", undone && session.Project.AllClips.Count() == 3,
            "three original clips", session.Project.AllClips.Count().ToString(CultureInfo.InvariantCulture));
        var allTracks = TimelineEditor.SplitClipsAt(project, Array.Empty<string>(), 3_000_000);
        t.Assert("empty selection splits all intersecting tracks", allTracks.Ok && allTracks.CreatedClipIds.Count == 2,
            "2 tails", allTracks.CreatedClipIds.Count.ToString(CultureInfo.InvariantCulture));
    }

    private static void CrossTrackMove(Ctx t)
    {
        var project = TwoTrackProject();
        project = Must(TimelineEditor.AddClip(project, Clip("c1", "t1", "a1", 1_000_000, 2_000_000, 3_000_000)));
        project = Must(TimelineEditor.AddTrack(project, new Track { Id = "a1track", Name = "A1", Kind = "audio", Index = 2 }));

        var moved = Must(TimelineEditor.MoveClipToTrack(project, "c1", "t2"));
        var clip = moved.FindClip("c1")!.Value.Clip;
        t.Equal("clip keeps its id", "c1", clip.Id);
        t.Equal("clip reports the new track", "t2", clip.TrackId);
        t.EqualLong("start unchanged", 1_000_000, clip.TimelineStartUs);
        t.EqualLong("source in unchanged", 2_000_000, clip.SourceInUs);
        t.EqualLong("duration unchanged", 3_000_000, clip.SourceDurationUs);
        t.Equal("old track is empty", 0, moved.FindTrack("t1")!.Clips.Count);
        t.Equal("new track holds it", 1, moved.FindTrack("t2")!.Clips.Count);

        var incompatible = TimelineEditor.MoveClipToTrack(project, "c1", "a1track");
        t.Assert("video clip refused on an audio track",
            !incompatible.Ok && incompatible.Error?.Code == "incompatible_track_kind",
            "incompatible_track_kind", incompatible.Error?.Code ?? "ok");

        var unknownTrack = TimelineEditor.MoveClipToTrack(project, "c1", "nope");
        t.Assert("unknown track rejected", !unknownTrack.Ok && unknownTrack.Error?.Code == "track_not_found",
            "track_not_found", unknownTrack.Error?.Code ?? "ok");
    }

    private static void DeleteAndRemoveTrack(Ctx t)
    {
        var project = TwoTrackProject();
        project = Must(TimelineEditor.AddClip(project, Clip("c1", "t1", "a1", 0, 0, 2_000_000)));

        var notEmpty = TimelineEditor.RemoveTrack(project, "t1");
        t.Assert("track with clips cannot be removed",
            !notEmpty.Ok && notEmpty.Error?.Code == "track_not_empty", "track_not_empty", notEmpty.Error?.Code ?? "ok");

        var deleted = Must(TimelineEditor.DeleteClip(project, "c1"));
        t.EqualLong("deleting the only clip empties the timeline", 0, deleted.DurationUs);

        var removed = Must(TimelineEditor.RemoveTrack(deleted, "t1"));
        t.Equal("track removed", 1, removed.Tracks.Count);
        t.Equal("layers renumbered", "0", string.Join(",", removed.Tracks.Select(x => x.Index)));

        var missing = TimelineEditor.DeleteClip(project, "nope");
        t.Assert("deleting an unknown clip is an error",
            !missing.Ok && missing.Error?.Code == "clip_not_found", "clip_not_found", missing.Error?.Code ?? "ok");
    }

    private static void AddClipRejections(Ctx t)
    {
        var project = TwoTrackProject();

        void Expect(string name, TimelineClip clip, string code)
        {
            var result = TimelineEditor.AddClip(project, clip);
            t.Assert(name, !result.Ok && result.Error?.Code == code, code, result.Error?.Code ?? "ok");
        }

        Expect("unknown asset", Clip("c1", "t1", "missing", 0, 0, 1_000_000), "unknown_asset");
        Expect("unknown track", Clip("c1", "nope", "a1", 0, 0, 1_000_000), "track_not_found");
        Expect("negative start", Clip("c1", "t1", "a1", -5, 0, 1_000_000), "negative_timeline_start");
        Expect("zero duration", Clip("c1", "t1", "a1", 0, 0, 0), "zero_duration");
        Expect("negative in-point", Clip("c1", "t1", "a1", 0, -10, 1_000_000), "invalid_source_range");
        Expect("source range past the media", Clip("c1", "t1", "a1", 0, 19_500_000, 1_000_000), "invalid_source_range");
        Expect("empty id", Clip("", "t1", "a1", 0, 0, 1_000_000), "invalid_value");

        var added = Must(TimelineEditor.AddClip(project, Clip("c1", "t1", "a1", 0, 0, 1_000_000)));
        var duplicate = TimelineEditor.AddClip(added, Clip("c1", "t2", "a1", 0, 0, 1_000_000));
        t.Assert("duplicate clip id rejected",
            !duplicate.Ok && duplicate.Error?.Code == "duplicate_clip_id", "duplicate_clip_id", duplicate.Error?.Code ?? "ok");

        var duplicateTrack = TimelineEditor.AddTrack(project, new Track { Id = "t1", Kind = "video" });
        t.Assert("duplicate track id rejected",
            !duplicateTrack.Ok && duplicateTrack.Error?.Code == "duplicate_track_id", "duplicate_track_id", duplicateTrack.Error?.Code ?? "ok");

        var badKind = TimelineEditor.AddTrack(project, new Track { Id = "tx", Kind = "subtitle" });
        t.Assert("unknown track kind rejected",
            !badKind.Ok && badKind.Error?.Code == "invalid_track_kind", "invalid_track_kind", badKind.Error?.Code ?? "ok");
    }

    private static void ValidatorRelationships(Ctx t)
    {
        static string Codes(ProjectFile p) =>
            string.Join(",", ProjectValidator.Validate(p)
                .Where(i => i.Severity == ValidationSeverity.Error)
                .Select(i => i.Code)
                .Distinct());

        var project = TwoTrackProject();
        project = Must(TimelineEditor.AddClip(project, Clip("c1", "t1", "a1", 0, 0, 1_000_000)));

        var duplicated = project.Clone();
        duplicated.Tracks[1].Clips.Add(Clip("c1", "t2", "a1", 0, 0, 1_000_000));
        t.Assert("duplicate clip id detected", Codes(duplicated).Contains("duplicate_clip_id", StringComparison.Ordinal),
            "duplicate_clip_id", Codes(duplicated));

        var mismatch = project.Clone();
        mismatch.Tracks[0].Clips[0] = mismatch.Tracks[0].Clips[0] with { TrackId = "t2" };
        t.Assert("clip/track mismatch detected", Codes(mismatch).Contains("clip_track_mismatch", StringComparison.Ordinal),
            "clip_track_mismatch", Codes(mismatch));

        var danglingAsset = project.Clone();
        danglingAsset.Tracks[0].Clips[0] = danglingAsset.Tracks[0].Clips[0] with { AssetId = "ghost" };
        t.Assert("unknown asset reference detected", Codes(danglingAsset).Contains("unknown_asset", StringComparison.Ordinal),
            "unknown_asset", Codes(danglingAsset));

        var negativeIn = project.Clone();
        negativeIn.Tracks[0].Clips[0] = negativeIn.Tracks[0].Clips[0] with { SourceInUs = -1 };
        t.Assert("negative in-point detected", Codes(negativeIn).Contains("negative_source_in", StringComparison.Ordinal),
            "negative_source_in", Codes(negativeIn));

        var negativeStart = project.Clone();
        negativeStart.Tracks[0].Clips[0] = negativeStart.Tracks[0].Clips[0] with { TimelineStartUs = -1 };
        t.Assert("negative timeline start detected",
            Codes(negativeStart).Contains("negative_timeline_start", StringComparison.Ordinal),
            "negative_timeline_start", Codes(negativeStart));

        var tooLong = project.Clone();
        tooLong.Tracks[0].Clips[0] = tooLong.Tracks[0].Clips[0] with { SourceDurationUs = 99_000_000 };
        t.Assert("source range past the media detected",
            Codes(tooLong).Contains("source_range_exceeds_media", StringComparison.Ordinal),
            "source_range_exceeds_media", Codes(tooLong));

        var indexGap = project.Clone();
        indexGap.Tracks[1] = new Track { Id = "t2", Name = "V2", Kind = "video", Index = 5 };
        t.Assert("layer gap detected", Codes(indexGap).Contains("track_index_gap", StringComparison.Ordinal),
            "track_index_gap", Codes(indexGap));

        var badCanvas = project.Clone();
        t.Assert("zero canvas detected",
            Codes(new ProjectFile
            {
                SchemaVersion = 1,
                Id = "p",
                Name = "bad",
                Canvas = new CanvasSpec { Width = 0, Height = 0, FpsNum = 0, FpsDen = 0 },
                Assets = project.Assets,
                Tracks = project.Tracks,
            }).Contains("invalid_canvas", StringComparison.Ordinal),
            "invalid_canvas", "none");

        t.Equal("a valid project has no errors", 0, CountErrors(project));
    }

    private static void UndoRedo(Ctx t)
    {
        var project = TwoTrackProject();
        var session = new TimelineSession(project, historyLimit: 20);
        var states = new List<string> { ProjectStore.Serialize(session.Project) };

        foreach (var clip in new[]
                 {
                     Clip("c1", "t1", "a1", 0, 0, 2_000_000),
                     Clip("c2", "t1", "a1", 3_000_000, 0, 2_000_000),
                     Clip("c3", "t2", "a2", 0, 0, 1_000_000),
                 })
        {
            var result = session.Apply("add " + clip.Id, p => TimelineEditor.AddClip(p, clip));
            t.Assert("edit applied: " + clip.Id, result.Ok, "ok", result.Error?.Code ?? "ok");
            states.Add(ProjectStore.Serialize(session.Project));
        }

        t.Equal("history depth", 3, session.History.UndoDepth);

        var undone = 0;
        while (session.Undo(out var label))
        {
            undone++;
            t.Assert("undo label present", !string.IsNullOrWhiteSpace(label), "a label", label ?? "null");
        }

        t.Equal("undo count", 3, undone);
        t.Equal("fully undone state equals the original", states[0], ProjectStore.Serialize(session.Project));

        var redone = 0;
        while (session.Redo(out _))
        {
            redone++;
        }

        t.Equal("redo count", 3, redone);
        t.Equal("fully redone state equals the final state", states[^1], ProjectStore.Serialize(session.Project));
        // Redoing re-applies the edits, so they are undoable again; only the redo branch is empty.
        t.Assert("the redone edits are undoable again", session.CanUndo, "CanUndo true", "CanUndo false");
        t.Equal("undo depth restored", 3, session.History.UndoDepth);
        t.Assert("nothing left to redo", !session.CanRedo, "CanRedo false", "CanRedo true");
    }

    private static void RedoBranchInvalidation(Ctx t)
    {
        var project = TwoTrackProject();
        var session = new TimelineSession(project);
        session.Apply("add c1", p => TimelineEditor.AddClip(p, Clip("c1", "t1", "a1", 0, 0, 1_000_000)));
        session.Apply("add c2", p => TimelineEditor.AddClip(p, Clip("c2", "t1", "a1", 2_000_000, 0, 1_000_000)));

        session.Undo(out _);
        t.Assert("redo available after undo", session.CanRedo, "CanRedo true", "CanRedo false");

        var result = session.Apply("add c3", p => TimelineEditor.AddClip(p, Clip("c3", "t1", "a1", 4_000_000, 0, 1_000_000)));
        t.Assert("new edit applied", result.Ok, "ok", result.Error?.Code ?? "ok");
        t.Assert("redo branch cleared", !session.CanRedo, "CanRedo false", "CanRedo true");
        t.Assert("redo refused", !session.Redo(out _), "false", "true");

        var ids = string.Join(",", session.Project.Tracks[0].Clips.Select(c => c.Id));
        t.Equal("the undone clip is gone, the new one is present", "c1,c3", ids);
    }

    private static void FailedEditsNotRecorded(Ctx t)
    {
        var project = TwoTrackProject();
        project = Must(TimelineEditor.AddClip(project, Clip("c1", "t1", "a1", 0, 0, 3_000_000)));
        var session = new TimelineSession(project);
        var snapshot = ProjectStore.Serialize(session.Project);

        var failed = session.Apply("move onto itself", p => TimelineEditor.MoveClip(p, "c1", -1));
        t.Assert("edit refused", !failed.Ok, "an error", "ok");
        t.Equal("history untouched", 0, session.History.UndoDepth);
        t.Assert("undo unavailable", !session.CanUndo, "CanUndo false", "CanUndo true");
        t.Equal("project untouched", snapshot, ProjectStore.Serialize(session.Project));

        var unknown = session.Apply("delete ghost", p => TimelineEditor.DeleteClip(p, "ghost"));
        t.Assert("unknown clip refused", !unknown.Ok, "an error", "ok");
        t.Equal("still no history", 0, session.History.UndoDepth);
    }

    private static void HistoryLimit(Ctx t)
    {
        var project = TwoTrackProject();
        var session = new TimelineSession(project, historyLimit: 5);
        var states = new List<string> { ProjectStore.Serialize(session.Project) };

        for (var i = 0; i < 12; i++)
        {
            var id = "c" + i;
            var start = i * 1_000_000L;
            var result = session.Apply("add " + id, p => TimelineEditor.AddClip(p, Clip(id, "t1", "a1", start, 0, 500_000)));
            if (result.Ok)
            {
                states.Add(ProjectStore.Serialize(session.Project));
            }
        }

        t.Equal("history capped at the limit", 5, session.History.UndoDepth);
        t.Equal("all twelve edits applied", 12, states.Count - 1);

        for (var i = 0; i < 5; i++)
        {
            t.Assert($"undo {i + 1} succeeds", session.Undo(out _), "true", "false");
        }

        t.Assert("sixth undo refused", !session.Undo(out _), "false", "true");
        t.Equal("state is the oldest retained one", states[7], ProjectStore.Serialize(session.Project));
    }

    private static void SnapTolerance(Ctx t)
    {
        const long targetUs = 5_000_000;
        var candidates = new List<SnapCandidate> { new(targetUs, SnapTargetKind.ClipStart, "c1", 0) };

        foreach (var pps in new[] { 2.0, 10.0, 100.0, 600.0 })
        {
            var fivePixels = (long)Math.Round(5 / pps * 1_000_000);
            var twentyPixels = (long)Math.Round(20 / pps * 1_000_000);

            var near = SnapEngine.Snap(targetUs + fivePixels, candidates, pps);
            t.Assert($"5 px away snaps at {pps} px/s", near.Snapped && near.Us == targetUs,
                $"snapped to {targetUs}", near.Describe());

            var far = SnapEngine.Snap(targetUs + twentyPixels, candidates, pps);
            t.Assert($"20 px away does not snap at {pps} px/s", !far.Snapped,
                "no snap", far.Describe());
        }

        // A tolerance given in pixels must translate through the zoom, not be a fixed microsecond
        // distance: 5 px at 2 px/s is 2.5 s, 5 px at 600 px/s is 8.3 ms.
        var wide = SnapEngine.Snap(targetUs + 2_000_000, candidates, 2.0);
        var narrow = SnapEngine.Snap(targetUs + 2_000_000, candidates, 600.0);
        t.Assert("the same distance snaps only when the zoom makes it small on screen",
            wide.Snapped && !narrow.Snapped,
            "snap at 2 px/s and not at 600 px/s",
            $"wide={wide.Snapped}, narrow={narrow.Snapped}");
    }

    private static void SnapTieBreak(Ctx t)
    {
        const long centre = 4_000_000;
        var playhead = new SnapCandidate(centre + 10_000, SnapTargetKind.Playhead);
        var clipStart = new SnapCandidate(centre - 10_000, SnapTargetKind.ClipStart, "c9", 0);

        var first = SnapEngine.Snap(centre, new[] { playhead, clipStart }, 100.0);
        var second = SnapEngine.Snap(centre, new[] { clipStart, playhead }, 100.0);
        t.Assert("equidistant candidates resolve the same way regardless of order",
            first.Us == second.Us && first.Target?.Kind == second.Target?.Kind,
            "identical result for both orders",
            $"{first.Describe()} vs {second.Describe()}");
        t.EqualLong("the lower timeline position wins the tie", centre - 10_000, first.Us);

        var samePosition = new[]
        {
            new SnapCandidate(centre, SnapTargetKind.ClipStart, "c9", 0),
            new SnapCandidate(centre, SnapTargetKind.Playhead),
        };
        var same = SnapEngine.Snap(centre + 1_000, samePosition, 600.0);
        t.Equal("kind priority breaks a same-position tie", SnapTargetKind.Playhead, same.Target?.Kind);

        var none = SnapEngine.Snap(centre, Array.Empty<SnapCandidate>(), 100.0);
        t.Assert("no candidates means no snap", !none.Snapped && none.Us == centre, "free position", none.Describe());

        var project = TwoTrackProject();
        project = Must(TimelineEditor.AddClip(project, Clip("scrub-v", "t1", "a1", 1_000_000, 0, 1_000_000)));
        project = Must(TimelineEditor.AddClip(project, Clip("scrub-a", "t2", "a2", 3_000_000, 0, 1_000_000)));
        var scrub = SnapEngine.CollectForScrub(project);
        t.Assert("scrub candidates include clip edges on every track",
            scrub.Any(c => c.ClipId == "scrub-v" && c.Kind == SnapTargetKind.ClipStart)
            && scrub.Any(c => c.ClipId == "scrub-a" && c.Kind == SnapTargetKind.ClipEnd),
            "both track edges", string.Join(", ", scrub.Select(c => c.Describe())));
    }

    private static void ZoomAndConversion(Ctx t)
    {
        t.Equal("zoom floor", 2.0, TimelineMath.ClampPixelsPerSecond(0.25));
        t.Equal("zoom ceiling", 600.0, TimelineMath.ClampPixelsPerSecond(10_000));
        t.Equal("NaN zoom falls back to the floor", 2.0, TimelineMath.ClampPixelsPerSecond(double.NaN));

        foreach (var pps in new[] { 2.0, 7.5, 100.0, 600.0 })
        {
            foreach (var us in new[] { 0L, 1L, 1_234_567L, 3_600_000_000L })
            {
                var pixels = TimelineMath.MicrosecondsToPixels(us, pps);
                var back = TimelineMath.PixelsToMicroseconds(pixels, pps);
                t.Assert($"round trip at {pps} px/s for {us} us", Math.Abs(back - us) <= 1,
                    us.ToString(CultureInfo.InvariantCulture), back.ToString(CultureInfo.InvariantCulture));
            }

            var step = TimelineMath.RulerStepUs(pps);
            var stepPixels = step / 1_000_000.0 * pps;
            t.Assert($"ruler step at {pps} px/s is wide enough", step > 0 && stepPixels >= 79.9,
                ">= 80 px", stepPixels.ToString("0.0", CultureInfo.InvariantCulture));
        }

        t.Equal("timecode with hours", "1:02:03.456", TimelineMath.FormatTimecode(3_723_456_000));
        t.Equal("timecode under an hour", "02:03.456", TimelineMath.FormatTimecode(123_456_000));
        t.EqualLong("frame duration of 30000/1001", 33_367, TimelineMath.FrameDurationUs(30000, 1001));
        t.EqualLong("frame duration of 30/1", 33_333, TimelineMath.FrameDurationUs(30, 1));
    }

    private static void LoadRejections(Ctx t)
    {
        var project = TwoTrackProject();
        project = Must(TimelineEditor.AddClip(project, Clip("c1", "t1", "a1", 0, 0, 1_000_000)));

        var corrupt = t.Path("corrupt.reatl");
        File.WriteAllText(corrupt, "{ \"schema_version\": 1, \"tracks\": [ ");
        var corruptHash = Hash(corrupt);
        var corruptLoad = ProjectStore.Load(corrupt);
        t.Assert("corrupt JSON rejected", !corruptLoad.Ok && corruptLoad.ErrorCode == "corrupt_json",
            "corrupt_json", corruptLoad.ErrorCode ?? "ok");
        t.Equal("corrupt file left untouched", corruptHash, Hash(corrupt));

        var truncated = t.Path("truncated.reatl");
        var good = ProjectStore.Serialize(project);
        File.WriteAllText(truncated, good[..(good.Length / 2)]);
        var truncatedLoad = ProjectStore.Load(truncated);
        t.Assert("truncated document rejected",
            !truncatedLoad.Ok && truncatedLoad.ErrorCode is "corrupt_json" or "invalid_project",
            "corrupt_json or invalid_project", truncatedLoad.ErrorCode ?? "ok");

        var newer = t.Path("newer.reatl");
        File.WriteAllText(newer, "{ \"schema_version\": 2, \"id\": \"x\", \"canvas\": {} }");
        var newerLoad = ProjectStore.Load(newer);
        t.Assert("newer schema rejected", !newerLoad.Ok && newerLoad.ErrorCode == "unsupported_version",
            "unsupported_version", newerLoad.ErrorCode ?? "ok");

        var noVersion = t.Path("noversion.reatl");
        File.WriteAllText(noVersion, "{ \"id\": \"x\" }");
        var noVersionLoad = ProjectStore.Load(noVersion);
        t.Assert("missing schema_version rejected",
            !noVersionLoad.Ok && noVersionLoad.ErrorCode == "missing_version",
            "missing_version", noVersionLoad.ErrorCode ?? "ok");

        // A present-but-wrong-typed version is corrupt, not merely absent: the message must not send
        // anyone looking for a field that is right there.
        var stringVersion = t.Path("stringversion.reatl");
        File.WriteAllText(stringVersion, "{ \"schema_version\": \"one\", \"id\": \"x\" }");
        var stringVersionLoad = ProjectStore.Load(stringVersion);
        t.Assert("non-numeric schema_version reported as corrupt",
            !stringVersionLoad.Ok && stringVersionLoad.ErrorCode == "corrupt_json",
            "corrupt_json", stringVersionLoad.ErrorCode ?? "ok");
        t.Assert("and the message explains why",
            stringVersionLoad.Message?.Contains("must be a number", StringComparison.Ordinal) == true,
            "a message saying schema_version must be a number", stringVersionLoad.Message ?? "none");

        var invalid = t.Path("invalid.reatl");
        var broken = project.Clone();
        broken.Tracks[0].Clips[0] = broken.Tracks[0].Clips[0] with { SourceInUs = -5 };
        var invalidLoad = WriteRawAndLoad(invalid, ProjectStore.SerializeUncheckedForTests(broken));
        t.Assert("invariant violation rejected", !invalidLoad.Ok && invalidLoad.ErrorCode == "invalid_project",
            "invalid_project", invalidLoad.ErrorCode ?? "ok");

        var missing = ProjectStore.Load(t.Path("nothing-here.reatl"));
        t.Assert("missing file rejected", !missing.Ok && missing.ErrorCode == "not_found",
            "not_found", missing.ErrorCode ?? "ok");
    }

    private static ProjectLoadResult WriteRawAndLoad(string path, string json)
    {
        File.WriteAllText(path, json);
        return ProjectStore.Load(path);
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    }

    private static void MediaAvailabilityWarnings(Ctx t)
    {
        var workRoot = System.IO.Path.GetDirectoryName(t.Path("x"))!;
        // Deliberately not "present.mp4": the fixture's offline asset is "a2-not-present.mp4", and a
        // substring match on the file name would count that unrelated warning as this one.
        var present = System.IO.Path.Combine(workRoot, "available-media.mp4");
        File.WriteAllBytes(present, new byte[1024]);

        var project = TwoTrackProject();
        project.Assets[0] = SyntheticAsset("a1", 20_000_000, present);
        project.Assets[0] = WithIdentity(project.Assets[0], sizeBytes: 1024, mtimeTicks: File.GetLastWriteTimeUtc(present).Ticks);
        project = Must(TimelineEditor.AddClip(project, Clip("c1", "t1", "a1", 0, 0, 1_000_000)));

        var path = t.Path("availability.reatl");
        ProjectStore.Save(project, path);

        var load = ProjectStore.Load(path);
        t.Assert("project with offline media still loads", load.Ok, "ok", load.ErrorCode ?? "ok");
        // The fixture carries a second, deliberately offline asset, so the warning count is not zero;
        // what matters is that the present file produces none.
        t.Equal("no warning about the present asset", 0,
            load.Warnings.Count(w => w.Message.Contains("available-media.mp4", StringComparison.Ordinal)));
        t.Equal("the offline asset is reported", 1, load.Warnings.Count(w => w.Code == "media_missing"));
        t.Equal("asset reported present", MediaAvailability.Available, load.Project!.Assets[0].Availability);

        File.WriteAllBytes(present, new byte[2048]);
        var changedLoad = ProjectStore.Load(path);
        t.Assert("changed file loads with a warning",
            changedLoad.Ok
            && changedLoad.Warnings.Count(w => w.Code == "media_changed") == 1
            && changedLoad.Warnings.Any(w => w.Message.Contains("available-media.mp4", StringComparison.Ordinal)),
            "one media_changed warning naming available-media.mp4",
            string.Join(",", changedLoad.Warnings.Select(w => w.Code + ":" + w.Message)));
        t.Equal("asset reported changed", MediaAvailability.Changed, changedLoad.Project!.Assets[0].Availability);

        File.Delete(present);
        var missingLoad = ProjectStore.Load(path);
        t.Assert("deleted file loads with a warning",
            missingLoad.Ok
            && missingLoad.Warnings.Any(w => w.Code == "media_missing"
                && w.Message.Contains("available-media.mp4", StringComparison.Ordinal)),
            "a media_missing warning naming available-media.mp4",
            string.Join(",", missingLoad.Warnings.Select(w => w.Code + ":" + w.Message)));
        t.Equal("asset reported missing", MediaAvailability.Missing, missingLoad.Project!.Assets[0].Availability);
    }

    private static MediaAsset WithIdentity(MediaAsset asset, long sizeBytes, long mtimeTicks) => new()
    {
        Id = asset.Id,
        Path = asset.Path,
        SizeBytes = sizeBytes,
        MtimeTicks = mtimeTicks,
        DurationUs = asset.DurationUs,
        Width = asset.Width,
        Height = asset.Height,
        FpsNum = asset.FpsNum,
        FpsDen = asset.FpsDen,
        HasAudio = asset.HasAudio,
        AudioSampleRate = asset.AudioSampleRate,
        AudioChannels = asset.AudioChannels,
    };

    private static void AtomicSave(Ctx t)
    {
        var project = TwoTrackProject();
        var path = t.Path("atomic.reatl");
        var first = ProjectStore.Save(project, path);
        var firstText = File.ReadAllText(path);
        t.Assert("first save wrote the file", firstText.Contains("\"schema_version\": 1", StringComparison.Ordinal),
            "a project document", firstText[..Math.Min(40, firstText.Length)]);

        var edited = Must(TimelineEditor.AddClip(first, Clip("c1", "t1", "a1", 0, 0, 2_000_000)));
        var second = ProjectStore.Save(edited, path);
        var secondText = File.ReadAllText(path);
        t.Assert("second save replaced the document", secondText.Contains("\"c1\"", StringComparison.Ordinal),
            "a document containing c1", "c1 missing");
        t.Assert("previous version kept as .bak",
            File.Exists(path + ".bak") && File.ReadAllText(path + ".bak") == firstText,
            "the first document in .bak", File.Exists(path + ".bak") ? "present" : "missing");

        // A failure between writing the temp file and moving it must leave the destination intact.
        var beforeFailure = File.ReadAllText(path);
        var failing = Must(TimelineEditor.AddClip(second, Clip("c2", "t1", "a1", 5_000_000, 0, 1_000_000)));
        ProjectStore.BeforeCommitForTests = _ => throw new IOException("simulated disk failure");
        string code;
        try
        {
            ProjectStore.Save(failing, path);
            code = "no exception";
        }
        catch (ProjectFormatException ex)
        {
            code = ex.Code;
        }
        finally
        {
            ProjectStore.BeforeCommitForTests = null;
        }

        t.Equal("simulated failure surfaces as io_error", "io_error", code);
        t.Equal("destination untouched by the failed save", beforeFailure, File.ReadAllText(path));
        var leftovers = Directory.GetFiles(System.IO.Path.GetDirectoryName(path)!, "atomic.reatl.tmp-*");
        t.Equal("no temp file left behind", 0, leftovers.Length);

        ProjectStore.BeforeCommitForTests = null;
        var nested = System.IO.Path.Combine(path, "nested", "x.reatl");
        t.Assert("saving under a file path is refused", !File.Exists(nested),
            "no file created", "a file appeared");

        string badPathCode;
        try
        {
            ProjectStore.Save(project, nested);
            badPathCode = "no exception";
        }
        catch (ProjectFormatException ex)
        {
            badPathCode = ex.Code;
        }

        t.Equal("and reports io_error", "io_error", badPathCode);
        t.Equal("destination still intact after the bad path", beforeFailure, File.ReadAllText(path));
    }

    private static void DeterministicSerialization(Ctx t)
    {
        var a = TwoTrackProject();
        var b = TwoTrackProject();
        t.Equal("two identical projects serialize identically",
            ProjectStore.Serialize(a), ProjectStore.Serialize(b));

        var path = t.Path("stable.reatl");
        var saved = ProjectStore.Save(a, path);
        var loaded = ProjectStore.Load(path).Project!;
        t.Equal("save/load/save is byte-identical",
            ProjectStore.Serialize(saved), ProjectStore.Serialize(loaded));

        // Clip order inside a track must not depend on insertion order.
        var one = Must(TimelineEditor.AddClip(a, Clip("c1", "t1", "a1", 0, 0, 1_000_000)));
        one = Must(TimelineEditor.AddClip(one, Clip("c2", "t1", "a1", 4_000_000, 0, 1_000_000)));
        var other = Must(TimelineEditor.AddClip(b, Clip("c1", "t1", "a1", 0, 0, 1_000_000)));
        other = Must(TimelineEditor.AddClip(other, Clip("c2", "t1", "a1", 4_000_000, 0, 1_000_000)));
        t.Equal("clips sort by start", ProjectStore.Serialize(one), ProjectStore.Serialize(other));
    }

    private static void LargeTimestamps(Ctx t)
    {
        var project = TwoTrackProject();
        const long hugeStart = 9_000_000_000_000; // ~104 days, well past any realistic sequence
        project = Must(TimelineEditor.AddClip(project, Clip("c1", "t1", "a1", hugeStart, 10, 1_000_000)));

        var path = t.Path("huge.reatl");
        ProjectStore.Save(project, path);
        var loaded = ProjectStore.Load(path).Project!;
        var clip = loaded.FindClip("c1")!.Value.Clip;

        t.EqualLong("huge start preserved", hugeStart, clip.TimelineStartUs);
        t.EqualLong("huge end preserved", hugeStart + 1_000_000, clip.TimelineEndUs);
        t.EqualLong("duration preserved", hugeStart + 1_000_000, loaded.DurationUs);

        var pixels = TimelineMath.MicrosecondsToPixels(hugeStart, 100.0);
        t.Assert("huge positions convert to finite pixels", !double.IsInfinity(pixels) && !double.IsNaN(pixels),
            "a finite number", pixels.ToString(CultureInfo.InvariantCulture));

        var moved = Must(TimelineEditor.MoveClip(loaded, "c1", hugeStart + 5_000_000));
        t.EqualLong("editing near the limit still works",
            hugeStart + 5_000_000, moved.FindClip("c1")!.Value.Clip.TimelineStartUs);
    }

    private static void EdgeCases(Ctx t)
    {
        var project = TwoTrackProject();

        var oneMicrosecond = Must(TimelineEditor.AddClip(project, Clip("c1", "t1", "a1", 0, 0, 1)));
        t.EqualLong("a one-microsecond clip is legal", 1, oneMicrosecond.DurationUs);

        var atEnd = Must(TimelineEditor.AddClip(project, Clip("c2", "t1", "a1", 0, 19_000_000, 1_000_000)));
        t.EqualLong("a clip ending exactly at the media end is legal",
            20_000_000, atEnd.FindClip("c2")!.Value.Clip.SourceOutUs);

        var pastEnd = TimelineEditor.AddClip(project, Clip("c3", "t1", "a1", 0, 19_000_000, 1_000_001));
        t.Assert("one microsecond past the media is refused",
            !pastEnd.Ok && pastEnd.Error?.Code == "invalid_source_range", "invalid_source_range", pastEnd.Error?.Code ?? "ok");

        var adjacent = Must(TimelineEditor.AddClip(project, Clip("c4", "t1", "a1", 0, 0, 2_000_000)));
        adjacent = Must(TimelineEditor.AddClip(adjacent, Clip("c5", "t1", "a1", 2_000_000, 0, 2_000_000)));
        t.Equal("touching clips are not an overlap", 0, CountErrors(adjacent));
        t.EqualLong("and duration is their sum", 4_000_000, adjacent.DurationUs);

        var splitOneMicrosecond = TimelineEditor.SplitClip(oneMicrosecond, "c1", 0 + 0, "x");
        t.Assert("cannot split a one-microsecond clip at its start",
            !splitOneMicrosecond.Ok && splitOneMicrosecond.Error?.Code == "split_outside_clip",
            "split_outside_clip", splitOneMicrosecond.Error?.Code ?? "ok");

        var twoMicroseconds = Must(TimelineEditor.AddClip(project, Clip("c6", "t1", "a1", 0, 0, 2)));
        var split = TimelineEditor.SplitClip(twoMicroseconds, "c6", 1, "c6b");
        t.Assert("a two-microsecond clip splits at 1 us", split.Ok, "ok", split.Error?.Code ?? "ok");
        t.EqualLong("head is 1 us", 1, split.Project!.FindClip("c6")!.Value.Clip.SourceDurationUs);
        t.EqualLong("tail is 1 us", 1, split.Project!.FindClip("c6b")!.Value.Clip.SourceDurationUs);

        var emptyCanvas = new CanvasSpec { Width = 1, Height = 1, FpsNum = 1, FpsDen = 1 };
        t.EqualLong("a 1 fps canvas has a one-second frame", 1_000_000,
            emptyCanvas.FrameDurationUs);
    }

    private static void RandomSequences(Ctx t)
    {
        var rng = new Random(20261026);
        var project = TwoTrackProject();
        project = Must(TimelineEditor.AddClip(project, Clip("seed1", "t1", "a1", 0, 0, 2_000_000)));
        project = Must(TimelineEditor.AddClip(project, Clip("seed2", "t1", "a1", 3_000_000, 0, 2_000_000)));
        project = Must(TimelineEditor.AddClip(project, Clip("seed3", "t2", "a2", 1_000_000, 0, 2_000_000)));

        var applied = 0;
        var refused = 0;
        var invariantBreaks = 0;
        var atomicityBreaks = 0;
        var examples = new List<string>();

        for (var step = 0; step < 300; step++)
        {
            var snapshot = ProjectStore.Serialize(project);
            var clips = project.AllClips.ToList();
            var clipId = clips.Count > 0 ? clips[rng.Next(clips.Count)].Id : "none";
            var trackId = project.Tracks.Count > 0 ? project.Tracks[rng.Next(project.Tracks.Count)].Id : "none";

            EditResult result;
            switch (rng.Next(9))
            {
                case 0:
                    result = TimelineEditor.MoveClip(project, clipId, rng.Next(0, 14) * 500_000L);
                    break;
                case 1:
                    result = TimelineEditor.TrimClipStart(project, clipId, rng.Next(0, 20) * 500_000L);
                    break;
                case 2:
                    result = TimelineEditor.TrimClipEnd(project, clipId, rng.Next(0, 40) * 500_000L);
                    break;
                case 3:
                    result = TimelineEditor.SplitClip(project, clipId,
                        clips.Count > 0 ? clips[rng.Next(clips.Count)].TimelineStartUs + rng.Next(0, 3_000_000) : 0,
                        "s" + step);
                    break;
                case 4:
                    result = TimelineEditor.DeleteClip(project, clipId);
                    break;
                case 5:
                    result = TimelineEditor.MoveClipToTrack(project, clipId, trackId);
                    break;
                case 6:
                    result = TimelineEditor.AddClip(project, Clip("r" + step, trackId, rng.Next(2) == 0 ? "a1" : "a2",
                        rng.Next(0, 10) * 500_000L, rng.Next(0, 10) * 500_000L, rng.Next(1, 6) * 500_000L));
                    break;
                case 7:
                    result = TimelineEditor.ReorderTrack(project, trackId, rng.Next(0, Math.Max(1, project.Tracks.Count)));
                    break;
                default:
                    result = TimelineEditor.DeleteClip(project, "does-not-exist");
                    break;
            }

            if (result.Ok && result.Project is not null)
            {
                project = result.Project;
                applied++;
                var errors = CountErrors(project);
                if (errors != 0)
                {
                    invariantBreaks++;
                    if (examples.Count < 5)
                    {
                        examples.Add($"step {step}: {errors} validation error(s) after a successful edit");
                    }
                }
            }
            else
            {
                refused++;
                if (ProjectStore.Serialize(project) != snapshot)
                {
                    atomicityBreaks++;
                    if (examples.Count < 5)
                    {
                        examples.Add($"step {step}: project changed after a refused edit");
                    }
                }
            }
        }

        t.Assert("random sequence applied a meaningful number of edits", applied >= 50,
            "at least 50 accepted edits", applied.ToString(CultureInfo.InvariantCulture));
        t.Equal("no invariant was broken by a successful edit", 0, invariantBreaks);
        t.Equal("no refused edit changed the project", 0, atomicityBreaks);
        t.Assert("the random sequence also exercised refusals", refused > 0,
            "at least one refused edit", refused.ToString(CultureInfo.InvariantCulture));
        foreach (var example in examples)
        {
            t.Fail("random sequence detail", "no anomaly", example);
        }
    }

    private static void NormalizationPurity(Ctx t)
    {
        // The mutating API is the hazard: with it, any caller holding the session's document could
        // reorder an undo snapshot. Its absence is part of the contract, so assert on the type.
        var mutating = typeof(ProjectFile).GetMethod("Normalize",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
        t.Assert("ProjectFile has no in-place Normalize", mutating is null, "no such method",
            mutating?.Name ?? "none");
        t.Assert("ProjectFile offers Normalized()",
            typeof(ProjectFile).GetMethod("Normalized") is not null, "Normalized()", "missing");

        var project = TwoTrackProject();
        project = Must(TimelineEditor.AddClip(project, Clip("c1", "t1", "a1", 4_000_000, 0, 1_000_000)));
        project = Must(TimelineEditor.AddClip(project, Clip("c2", "t1", "a1", 0, 0, 1_000_000)));

        var session = new TimelineSession(project, historyLimit: 10);
        var states = new List<string> { ProjectStore.Serialize(session.Project) };
        session.Apply("add c3", p => TimelineEditor.AddClip(p, Clip("c3", "t2", "a2", 1_000_000, 0, 1_000_000)));
        states.Add(ProjectStore.Serialize(session.Project));
        session.Apply("move c3", p => TimelineEditor.MoveClip(p, "c3", 2_000_000));
        states.Add(ProjectStore.Serialize(session.Project));

        var live = ProjectStore.Serialize(session.Project);
        var copy = session.Project.Normalized();

        t.Equal("Normalized() did not change the live document",
            live, ProjectStore.Serialize(session.Project));

        // Damaging the returned copy must be impossible to observe through the session or its history.
        copy.Tracks.Clear();
        copy.Assets.Clear();
        t.Equal("a gutted copy leaves the live document intact",
            live, ProjectStore.Serialize(session.Project));

        t.Assert("undo still available", session.Undo(out _), "true", "false");
        t.Equal("undo restores the exact previous state", states[1], ProjectStore.Serialize(session.Project));
        t.Assert("undo again", session.Undo(out _), "true", "false");
        t.Equal("undo restores the original state", states[0], ProjectStore.Serialize(session.Project));
        t.Assert("redo", session.Redo(out _), "true", "false");
        t.Equal("redo restores the exact state", states[1], ProjectStore.Serialize(session.Project));

        // Reordering happens on a copy and renumbers layers there only.
        var shuffled = session.Project.Clone();
        shuffled.Tracks.Reverse();
        for (var i = 0; i < shuffled.Tracks.Count; i++)
        {
            shuffled.Tracks[i] = new Track
            {
                Id = shuffled.Tracks[i].Id, Name = shuffled.Tracks[i].Name, Kind = shuffled.Tracks[i].Kind,
                Index = shuffled.Tracks.Count - 1 - i, Muted = shuffled.Tracks[i].Muted,
                Hidden = shuffled.Tracks[i].Hidden, Locked = shuffled.Tracks[i].Locked, Clips = shuffled.Tracks[i].Clips,
            };
        }

        var normalized = shuffled.Normalized();
        t.Equal("normalized layers are contiguous", "0,1",
            string.Join(",", normalized.Tracks.Select(x => x.Index)));
        t.Equal("the source keeps its own layer values", "1,0",
            string.Join(",", shuffled.Tracks.Select(x => x.Index)));
        t.Equal("the session document was never involved", states[1], ProjectStore.Serialize(session.Project));
    }

    private static void ClipTransforms(Ctx t)
    {
        var project = TwoTrackProject();
        project = Must(TimelineEditor.AddClip(project, Clip("transform", "t1", "a1", 1_000_000, 0, 3_000_000)));

        project = Must(TimelineEditor.SetClipTransform(project, "transform", 1.25, 0.6, -45));
        var clip = project.FindClip("transform")!.Value.Clip;
        t.Equal("scale stored", 1.25, clip.Scale);
        t.Equal("opacity stored", 0.6, clip.Opacity);
        t.Equal("rotation stored", -45.0, clip.RotationDegrees);

        var composition = SequenceEvaluator.Evaluate(project, 1_500_000);
        var layer = composition.VideoLayers.Single();
        t.Equal("scale reaches the composition", 1.25, layer.Scale);
        t.Equal("opacity reaches the composition", 0.6, layer.Opacity);
        t.Equal("rotation reaches the composition", -45.0, layer.RotationDegrees);

        var reloaded = ProjectStore.Deserialize(ProjectStore.Serialize(project));
        var persisted = reloaded.FindClip("transform")!.Value.Clip;
        t.Equal("scale survives save/load", 1.25, persisted.Scale);
        t.Equal("opacity survives save/load", 0.6, persisted.Opacity);
        t.Equal("rotation survives save/load", -45.0, persisted.RotationDegrees);

        var bad = TimelineEditor.SetClipTransform(project, "transform", 4.1, 0.6, 0);
        t.Assert("out-of-range scale is refused without mutation", !bad.Ok && project.FindClip("transform")!.Value.Clip.Scale == 1.25,
            "refused and unchanged", bad.Error?.Code ?? "accepted");

        var mediaPath = t.Path("transform-source.mp4");
        File.WriteAllBytes(mediaPath, new byte[] { 0 });
        var info = new FileInfo(mediaPath);
        var renderProject = BaseProject();
        renderProject.Assets.Clear();
        renderProject.Assets.Add(new MediaAsset
        {
            Id = "a1", Path = mediaPath, SizeBytes = info.Length, MtimeTicks = info.LastWriteTimeUtc.Ticks,
            DurationUs = 20_000_000, Width = 1280, Height = 720, FpsNum = 30, FpsDen = 1,
        });
        renderProject = Must(TimelineEditor.AddTrack(renderProject, new Track { Id = "t1", Name = "V1", Kind = "video", Index = 0 }));
        renderProject = Must(TimelineEditor.AddClip(renderProject, Clip("render-transform", "t1", "a1", 0, 0, 3_000_000)));
        renderProject = Must(TimelineEditor.SetClipTransform(renderProject, "render-transform", 1.25, 0.6, -45));
        var plan = RenderPlanBuilder.BuildFrame(renderProject, 0, new ExportRequest());
        t.Assert("render plan carries zoom, alpha and rotation", plan.FilterComplex.Contains("colorchannelmixer=aa=0.6", StringComparison.Ordinal)
            && plan.FilterComplex.Contains("rotate=-0.78539816", StringComparison.Ordinal)
            && plan.FilterComplex.Contains("scale=2400:1350", StringComparison.Ordinal),
            "zoom, alpha and rotation filters", plan.FilterComplex);
    }

    private static void ClipSpeedRemapping(Ctx t)
    {
        var project = TwoTrackProject();
        project = Must(TimelineEditor.AddClip(project, Clip("speed", "t1", "a1", 1_000_000, 0, 3_000_000)));
        project = Must(TimelineEditor.SetClipSpeed(project, "speed", 2.0));

        var clip = project.FindClip("speed")!.Value.Clip;
        t.Equal("speed ratio stored", 2.0, clip.SpeedRatio);
        t.EqualLong("2x halves timeline duration", 1_500_000, clip.TimelineDurationUs);
        t.EqualLong("clip end follows remapped duration", 2_500_000, clip.TimelineEndUs);
        t.EqualLong("project duration follows remapped clip", 2_500_000, project.DurationUs);
        t.EqualLong("timeline position maps to source at speed", 1_000_000,
            SequenceEvaluator.Evaluate(project, 1_500_000).VideoLayers.Single().SourceTimeUs);

        var reloaded = ProjectStore.Deserialize(ProjectStore.Serialize(project));
        t.Equal("speed survives save/load", 2.0, reloaded.FindClip("speed")!.Value.Clip.SpeedRatio);

        var invalid = TimelineEditor.SetClipSpeed(project, "speed", 4.1);
        t.Assert("out-of-range speed is refused without mutation", !invalid.Ok && project.FindClip("speed")!.Value.Clip.SpeedRatio == 2.0,
            "refused and unchanged", invalid.Error?.Code ?? "accepted");

        var session = new TimelineSession(project);
        t.Assert("speed edit enters undo history", session.Apply("Set clip speed", p => TimelineEditor.SetClipSpeed(p, "speed", 0.5)).Ok,
            "accepted", "refused");
        t.Equal("undo sees original speed", true, session.Undo(out _));
        t.Equal("undo restores speed", 2.0, session.Project.FindClip("speed")!.Value.Clip.SpeedRatio);
        t.Equal("redo sees speed edit", true, session.Redo(out _));
        t.Equal("redo restores changed speed", 0.5, session.Project.FindClip("speed")!.Value.Clip.SpeedRatio);

        var mediaPath = t.Path("speed-source.mp4");
        File.WriteAllBytes(mediaPath, new byte[] { 0 });
        var info = new FileInfo(mediaPath);
        var renderProject = BaseProject();
        renderProject.Assets.Clear();
        renderProject.Assets.Add(new MediaAsset
        {
            Id = "a1", Path = mediaPath, SizeBytes = info.Length, MtimeTicks = info.LastWriteTimeUtc.Ticks,
            DurationUs = 20_000_000, Width = 1280, Height = 720, FpsNum = 30, FpsDen = 1, HasAudio = true,
        });
        renderProject = Must(TimelineEditor.AddTrack(renderProject, new Track { Id = "t1", Name = "V1", Kind = "video", Index = 0 }));
        renderProject = Must(TimelineEditor.AddClip(renderProject, Clip("render-speed", "t1", "a1", 0, 0, 3_000_000)));
        renderProject = Must(TimelineEditor.SetClipSpeed(renderProject, "render-speed", 4.0));
        var plan = RenderPlanBuilder.Build(renderProject, new ExportRequest());
        t.Assert("render plan uses setpts and chained pitch-correct tempo", plan.FilterComplex.Contains("setpts=PTS/4", StringComparison.Ordinal)
            && plan.FilterComplex.Contains("atempo=2,atempo=2", StringComparison.Ordinal),
            "4x video and audio remapping filters", plan.FilterComplex);

        t.Equal("slow speed splits source at timeline boundary", 1_000_000,
            Must(TimelineEditor.SplitClip(Must(TimelineEditor.SetClipSpeed(project, "speed", 0.5)), "speed", 3_000_000))
                .FindClip("speed")!.Value.Clip.SourceDurationUs);
    }

    private static void ClipAudioControls(Ctx t)
    {
        var project = TwoTrackProject();
        project = Must(TimelineEditor.AddClip(project, Clip("audio", "t1", "a1", 0, 0, 3_000_000)));
        project = Must(TimelineEditor.SetClipAudio(project, "audio", 2.0, 0.25, 1_000_000, 2_000_000));
        var clip = project.FindClip("audio")!.Value.Clip;
        t.Equal("volume stored", 2.0, clip.Volume);
        t.Equal("pan stored", 0.25, clip.Pan);
        t.EqualLong("fade in stored", 1_000_000, clip.FadeInDurationUs);
        t.EqualLong("fade out stored", 2_000_000, clip.FadeOutDurationUs);

        var reloaded = ProjectStore.Deserialize(ProjectStore.Serialize(project));
        var persisted = reloaded.FindClip("audio")!.Value.Clip;
        t.Assert("audio values survive save/load", persisted.Volume == 2.0 && persisted.Pan == 0.25
            && persisted.FadeInDurationUs == 1_000_000 && persisted.FadeOutDurationUs == 2_000_000,
            "all controls persisted", ProjectStore.Serialize(reloaded));

        var composition = SequenceEvaluator.Evaluate(project, 500_000);
        t.Assert("audio values reach composition", composition.AudioLayers.Single().Volume == 2.0
            && composition.AudioLayers.Single().Pan == 0.25, "volume and pan", "missing");

        var clamped = Must(TimelineEditor.SetClipAudio(project, "audio", 1, 0, 99_000_000, -1));
        var clampedClip = clamped.FindClip("audio")!.Value.Clip;
        t.EqualLong("fade in clamps to clip duration", 3_000_000, clampedClip.FadeInDurationUs);
        t.EqualLong("negative fade out clamps to zero", 0, clampedClip.FadeOutDurationUs);

        var invalid = TimelineEditor.SetClipAudio(project, "audio", 4.1, 0, 0, 0);
        t.Assert("invalid volume is refused without mutation", !invalid.Ok && project.FindClip("audio")!.Value.Clip.Volume == 2.0,
            "refused and unchanged", invalid.Error?.Code ?? "accepted");

        var session = new TimelineSession(project);
        t.Assert("audio edit enters undo history", session.Apply("Set clip audio", p => TimelineEditor.SetClipAudio(p, "audio", 0.5, -1, 0, 0)).Ok,
            "accepted", "refused");
        t.Equal("audio undo", true, session.Undo(out _));
        t.Equal("undo restores gain", 2.0, session.Project.FindClip("audio")!.Value.Clip.Volume);
        t.Equal("audio redo", true, session.Redo(out _));
        t.Equal("redo restores pan", -1.0, session.Project.FindClip("audio")!.Value.Clip.Pan);

        var mediaPath = t.Path("audio-effects-source.mp4");
        File.WriteAllBytes(mediaPath, new byte[] { 0 });
        var info = new FileInfo(mediaPath);
        var renderProject = BaseProject();
        renderProject.Assets.Clear();
        renderProject.Assets.Add(new MediaAsset
        {
            Id = "a1", Path = mediaPath, SizeBytes = info.Length, MtimeTicks = info.LastWriteTimeUtc.Ticks,
            DurationUs = 20_000_000, Width = 1280, Height = 720, FpsNum = 30, FpsDen = 1, HasAudio = true,
        });
        renderProject = Must(TimelineEditor.AddTrack(renderProject, new Track { Id = "t1", Name = "V1", Kind = "video", Index = 0 }));
        renderProject = Must(TimelineEditor.AddClip(renderProject, Clip("render-audio", "t1", "a1", 0, 0, 3_000_000)));
        renderProject = Must(TimelineEditor.SetClipAudio(renderProject, "render-audio", 2, 0.25, 1_000_000, 2_000_000));
        var plan = RenderPlanBuilder.Build(renderProject, new ExportRequest());
        t.Assert("render plan carries gain, pan and fades", plan.FilterComplex.Contains("volume=2", StringComparison.Ordinal)
            && plan.FilterComplex.Contains("pan=stereo|c0=1*c0|c1=0.75*c1", StringComparison.Ordinal)
            && plan.FilterComplex.Contains("afade=t=in:st=0:d=1", StringComparison.Ordinal)
            && plan.FilterComplex.Contains("afade=t=out:st=1:d=2", StringComparison.Ordinal),
            "gain, pan and fade filters", plan.FilterComplex);
    }

    private static void PortableProjectSerialization(Ctx t)
    {
        var mediaDirectory = System.IO.Path.Combine(t.WorkRoot, "media");
        Directory.CreateDirectory(mediaDirectory);
        var mediaPath = System.IO.Path.Combine(mediaDirectory, "clip.mp4");
        File.WriteAllBytes(mediaPath, new byte[] { 1, 2, 3 });
        var file = new FileInfo(mediaPath);
        var project = BaseProject();
        project.Assets.Clear();
        project.Assets.Add(new MediaAsset
        {
            Id = "a1", Path = mediaPath, SizeBytes = file.Length, MtimeTicks = file.LastWriteTimeUtc.Ticks,
            DurationUs = 20_000_000, Width = 1280, Height = 720, FpsNum = 30, FpsDen = 1,
        });
        project = Must(TimelineEditor.AddTrack(project, new Track { Id = "t1", Name = "V1", Kind = "video", Index = 0 }));
        project = Must(TimelineEditor.AddClip(project, Clip("portable", "t1", "a1", 1_000_000, 2_000_000, 3_000_000)));
        project = Must(TimelineEditor.SetClipSpeed(project, "portable", 2));
        project = Must(TimelineEditor.SetClipAudio(project, "portable", 1.5, -0.25, 100_000, 200_000));
        var path = t.Path("portable.reaproj");
        ProjectSerialization.Save(project, new WorkspaceState { PlayheadUs = 1_500_000, PixelsPerSecond = 180, ScrollUs = 500_000 }, path);
        var raw = File.ReadAllText(path);
        var loaded = ProjectSerialization.Load(path);
        var clip = loaded.Project!.FindClip("portable")!.Value.Clip;
        t.Assert("reaproj stores relative asset links", raw.Contains("media", StringComparison.Ordinal) && !raw.Contains(mediaPath, StringComparison.OrdinalIgnoreCase), "relative media path", raw);
        t.Assert("reaproj resolves asset links and workspace state", loaded.Ok && loaded.Project!.Assets.Single().Path == mediaPath
            && clip.SpeedRatio == 2 && clip.Volume == 1.5 && clip.Pan == -0.25 && clip.FadeOutDurationUs == 200_000
            && loaded.Workspace!.PlayheadUs == 1_500_000 && loaded.Workspace.PixelsPerSecond == 180,
            "project and workspace round-trip", loaded.Message ?? "ok");
        t.Equal("relative path helper", System.IO.Path.Combine("media", "clip.mp4"), ProjectSerialization.ToStoredAssetPath(t.WorkRoot, mediaPath));
        t.Equal("missing reaproj reports not_found", "not_found", ProjectSerialization.Load(t.Path("missing.reaproj")).ErrorCode);
        File.WriteAllText(t.Path("corrupt.reaproj"), "{");
        t.Equal("corrupt reaproj reports corrupt_json", "corrupt_json", ProjectSerialization.Load(t.Path("corrupt.reaproj")).ErrorCode);
    }

    private static void ProductionExportEngine(Ctx t)
    {
        var hardware = HardwareProbe.ParseEncoders(" V..... h264_nvenc\n V..... h264_qsv\n V..... h264_amf");
        t.Assert("hardware parser finds all supported encoders", hardware.Supports(HardwareEncoder.Nvenc)
            && hardware.Supports(HardwareEncoder.QuickSync) && hardware.Supports(HardwareEncoder.AmdAmf),
            "NVENC, QSV and AMF", string.Join(',', hardware.Available));
        t.Equal("hardware preference is deterministic", HardwareEncoder.Nvenc, hardware.Preferred);

        var software = ExportEngine.ResolveOptions(ExportProfile.Custom,
            HardwareProbe.ParseEncoders(string.Empty), useHardware: true);
        t.Equal("missing hardware falls back to software", HardwareEncoder.Software, software.Encoder);
        t.Equal("software encoder name", "libx264", HardwareProbe.EncoderName(software.Encoder));

        var profiled = ExportEngine.ApplyProfile(BaseProject(), ExportProfile.UltraHd30);
        t.Equal("4K profile width", 3840, profiled.Canvas.Width);
        t.Equal("4K profile height", 2160, profiled.Canvas.Height);
        t.Equal("4K profile frame rate", 30, profiled.Canvas.FpsNum);
        var request = ExportEngine.CreateRequest(new ExportOptions(ExportProfile.YouTube1080, HardwareEncoder.Nvenc));
        t.Assert("profile generates capped hardware request", request.VideoEncoder == "h264_nvenc"
            && request.VideoBitrateKbps == 8_000 && request.MaxVideoBitrateKbps == 12_000 && request.Preset == "p5",
            "nvenc 8/12 Mbps request", $"{request.VideoEncoder} {request.VideoBitrateKbps}/{request.MaxVideoBitrateKbps} {request.Preset}");

        var mediaPath = t.Path("cancel-export-source.mp4");
        File.WriteAllBytes(mediaPath, new byte[] { 0 });
        var info = new FileInfo(mediaPath);
        var project = BaseProject();
        project.Assets.Clear();
        project.Assets.Add(new MediaAsset
        {
            Id = "a1", Path = mediaPath, SizeBytes = info.Length, MtimeTicks = info.LastWriteTimeUtc.Ticks,
            DurationUs = 20_000_000, Width = 1280, Height = 720, FpsNum = 30, FpsDen = 1, HasAudio = true,
        });
        project = Must(TimelineEditor.AddTrack(project, new Track { Id = "t1", Name = "V1", Kind = "video", Index = 0 }));
        project = Must(TimelineEditor.AddClip(project, Clip("cancel", "t1", "a1", 0, 0, 3_000_000)));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var output = t.Path("cancelled.mp4");
        var cancelled = new ExportEngine().ExportAsync(project, output,
            new ExportOptions(ExportProfile.Custom, HardwareEncoder.Software, ValidateOutput: false), null, cancellation.Token)
            .GetAwaiter().GetResult();
        t.Assert("cancelled export reports cancellation without output", !cancelled.Success && cancelled.Error == "cancelled" && !File.Exists(output),
            "cancelled with no output", $"success={cancelled.Success}, error={cancelled.Error}");
    }

    private static void SampleProject(Ctx t)
    {
        var sample = ProjectSample.Create(Array.Empty<string>());
        t.Equal("two tracks", 2, sample.Tracks.Count);
        t.Equal("three clips", 3, sample.AllClips.Count());
        t.EqualLong("duration", 9_500_000, sample.DurationUs);
        t.Equal("valid", 0, CountErrors(sample));

        var path = t.Path("sample.reatl");
        ProjectStore.Save(sample, path);
        var loaded = ProjectStore.Load(path);
        t.Assert("sample round-trips", loaded.Ok, "ok", loaded.ErrorCode ?? "ok");

        var info = ProjectInfo.BuildJson(loaded.Project!, path, loaded.Warnings);
        using var document = JsonDocument.Parse(info);
        var root = document.RootElement;
        t.Equal("info reports the duration", 9_500_000L, root.GetProperty("duration_us").GetInt64());
        t.Equal("info reports the clip count", 3, root.GetProperty("clips").GetArrayLength());
        t.Equal("info reports the track layers", 0,
            root.GetProperty("tracks").EnumerateArray().First().GetProperty("index").GetInt32());
        t.Equal("info reports the gap", 6_500_000L,
            root.GetProperty("clips").EnumerateArray().ElementAt(1).GetProperty("start_us").GetInt64());
    }
}
