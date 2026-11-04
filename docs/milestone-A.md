# Mission 002 — Milestone A: timeline data model and editing engine

**Status: complete and verified.** No GUI, compositing or multi-clip rendering was built; those are
Milestones B and C.

| item | value |
| --- | --- |
| branch | `feature/mission002-timeline-core` |
| baseline it builds on | `v0.1.1-mission001.5-verified` (`9242635`) |
| new checks | 222 (28 cases), all passing |
| Mission 001.5 regression | 49/49 still passing |
| suite | `tests\timeline-core.ps1`, report `reports\timeline-core.json` |

## 1. What was added

| file | responsibility |
| --- | --- |
| `src/ReaVideoTrim/Timeline/ProjectModels.cs` | document entities, deep clone, invariants (`ProjectValidator`) |
| `src/ReaVideoTrim/Timeline/TimelineEditor.cs` | the twelve editing operations, clone → mutate → validate → return |
| `src/ReaVideoTrim/Timeline/EditHistory.cs` | undo/redo (`EditHistory`) and the transactional `TimelineSession` |
| `src/ReaVideoTrim/Timeline/SnapEngine.cs` | snap candidates and deterministic nearest-target choice |
| `src/ReaVideoTrim/Timeline/TimelineMath.cs` | µs↔pixels, zoom clamping, ruler ladder, timecode |
| `src/ReaVideoTrim/Timeline/ProjectStore.cs` | `.reatl` read/write, version checks, atomic save |
| `src/ReaVideoTrim/Timeline/ProjectSample.cs` | the sample project and the `--project-info` view |
| `src/ReaVideoTrim/Timeline/TimelineSelfTest.cs` | the 222 checks, compiled into the app |
| `samples/milestone-A.reatl` | 2 tracks, 3 clips, one deliberate gap, 9.5 s |
| `tests/timeline-core.ps1` | builds, runs the suite, keeps the JSON report and the log |

New CLI modes (all call the same classes the future window will use):

```
ReaVideoTrim.exe --project-info <file.reatl> [--report <json>]
ReaVideoTrim.exe --project-validate <file.reatl> [--report <json>]
ReaVideoTrim.exe --project-sample <out.reatl> [--asset <video>]... [--report <json>]
ReaVideoTrim.exe --selftest [--report <json>] [--verbose]
```

## 2. The document format (`.reatl`, schema 1)

JSON, UTF-8 without BOM, indented, keys in `snake_case`. **Every timeline and source time is an
integer number of microseconds.** The only rational is the frame rate (`fps_num`/`fps_den`), stored
as two integers so 30000/1001 round-trips exactly instead of becoming 29.97.

```
project   schema_version, id, name, created_utc_us, modified_utc_us,
          canvas{width,height,fps_num,fps_den}, assets[], tracks[]
asset     id, path, size_bytes, mtime_ticks, duration_us, width, height,
          fps_num, fps_den, has_audio, audio_sample_rate, audio_channels
track     id, name, kind ("video"|"audio"), index, muted, hidden, locked, clips[]
clip      id, track_id, asset_id, name, enabled,
          timeline_start_us, source_in_us, source_duration_us
```

Two deliberate deviations from the design sketch in [mission002-design.md](mission002-design.md),
both documented here rather than silently changed:

1. **`source_duration_us` instead of `source_out_us`.** The design stored the source range twice
   (in and out). Storing in + duration keeps the quantity every operation actually needs — length —
   as the single source of truth, so a trim cannot leave in/out disagreeing. `SourceOutUs` is derived.
2. **`locked` and `hidden` are present from the start** alongside `muted`: the mission asked for
   mute/visibility, and locking is the flag the editor needs before drag operations exist.

`modified_utc_us` is the one mutable field (saving stamps it). Everything else is `init`-only, so an
edit has to produce a new document instead of rewriting the current one. That is what makes both
atomicity and undo cheap and exact.

### Invariants (validated on load, after every edit, and before every save)

- `schema_version` must be 1; a newer file is refused, never downgraded.
- ids are non-empty and unique per entity type; a clip's `track_id` must match the track holding it.
- `source_in_us >= 0`, `source_duration_us > 0`, `source_in + duration <= asset.duration_us`.
- `timeline_start_us >= 0`; clips on one track may not overlap; gaps are legal and are not stored.
- track layers are unique and contiguous `0..n-1`; canvas dimensions and rational fps are positive.
- assets may be offline: that is a warning (`media_missing` / `media_changed`), not a load failure, so
  a project keeps opening when a drive is unplugged.

## 3. Editing operations

| operation | semantics | refusals |
| --- | --- | --- |
| `AddTrack` / `RemoveTrack` / `ReorderTrack` | insert at a layer, renumber `0..n-1`; removal only when empty | duplicate id, bad kind, unknown track, non-empty track, out-of-range layer |
| `SetTrackFlags` | mute / hide / lock | unknown track |
| `AddClip` | validates every reference and range before touching the document | unknown asset or track, negative start, zero duration, out-of-range source, duplicate id |
| `MoveClip` | changes only `timeline_start_us`; rejects overlap (no ripple, no overwrite) | negative start, overlap |
| `MoveClipToTrack` | keeps id, source range and start; same track kind only | kind mismatch, unknown track |
| `TrimClipStart` | moves in-point and timeline start together so the visible material stays put | clamps at timeline 0 and at one microsecond of length |
| `TrimClipEnd` | moves the out-point only | clamps to the media end and to one microsecond |
| `SplitClip` | head keeps the id, tail gets a new one; cut position strictly inside | outside the clip, duplicate tail id |
| `DeleteClip` | removes the clip, leaving a gap | unknown clip |
| `TimelineDurationUs` | max clip end across all tracks | — |

Atomicity is structural: each operation clones the document, mutates the clone and returns either the
finished document or an error. There is no partial state to roll back, so a refused edit cannot
half-apply. The random-sequence case (A27) asserts both halves of that claim on 300 operations:
every accepted edit left zero validation errors, and every refused edit left the serialized document
byte-identical.

## 4. Undo/redo design

**Chosen: paired snapshots (memento), not inverse operations.** Each successful edit stores the state
before and after it. Undo restores the "before" document, redo the "after"; a new edit clears the redo
branch; refused edits never enter the history; the limit defaults to 100 and drops oldest-first.

Why snapshots: the editor already returns a fresh immutable document per edit, so a memento costs two
references. Inverse commands would need to be written and tested per operation, and a split-inverse
that is one microsecond off is a corruption bug that surfaces only in an export. The cost is memory,
bounded by the history limit and documented here. `TimelineSession` is the API the UI will drive:
`Apply(label, operation)`, `Undo`, `Redo`, `Reset`.

Verified: undo×3 returns the exact initial serialization; redo×3 returns the exact final one; after a
full redo the edits are undoable again (three-deep) and the redo branch is empty; the limit test
performs 12 edits with a limit of 5 and proves the sixth undo is refused and the state is the oldest
retained one.

## 5. Snapping and zoom

- Zoom is `pixels_per_second`, clamped to **2–600**. Conversions live in `TimelineMath`; microsecond
  rounding is half-away-from-zero, so the same click at the same zoom always yields the same value.
- Snap tolerance defaults to **8 px** and is converted through the active zoom
  (`toleranceUs = 8 / pps * 1e6`). Five pixels away snaps at every zoom tested (2, 10, 100, 600);
  twenty pixels does not. The same microsecond distance therefore snaps at 2 px/s and not at 600 px/s.
- Candidates: clip edges on the dragged clip's track and on the layers directly above/below, the
  playhead, sequence start and sequence end.
- Tie-break is a fixed total order: smaller pixel distance → smaller µs distance → lower timeline
  position → kind priority (playhead, clip start, clip end, sequence start, sequence end) → clip id.
  A19 asserts that passing the candidates in a different order changes nothing.
- Ruler steps follow a 1-2-5×10ⁿ ladder and are guaranteed to span ≥ 80 px at any zoom.

## 6. Persistence

`ProjectStore.Save` validates, writes `name.reatl.tmp-<8 hex>`, flushes to disk, copies the previous
document to `name.reatl.bak`, then moves the temp file into place. Any failure deletes the temp file
and leaves the destination byte-identical. A test seam
(`BeforeCommitForTests`) injects a disk failure between the write and the move: the file's SHA-256 is
unchanged and no `.tmp-*` file is left behind. Loading rejects `corrupt_json`, `missing_version`,
`unsupported_version`, `invalid_project` and `not_found` with distinct codes, and every rejection was
also exercised by hand through `--project-validate`.

Serialization is deterministic: identical documents produce identical text, and save → load → save is
byte-identical, because tracks and clips are ordered by layer/start before writing.

## 7. Test results

`tests\timeline-core.ps1` → **222 checks / 28 cases, PASS**, report `reports/timeline-core.json`,
log `logs/timeline-core-<stamp>.log`.

| case | checks | covers |
| --- | --- | --- |
| A01 | 8 | create, save, load, duration, availability |
| A02 | 5 | exact microsecond round trip (values appear verbatim) |
| A03 | 6 | multiple tracks, layers, reordering |
| A04 | 3 | gap arithmetic |
| A05 | 13 | split continuity, double split, duration preserved |
| A06 | 5 | split at/outside boundaries refused, nothing changed |
| A07 | 8 | trim-in moves material, clamps at zero and at 1 µs |
| A08 | 4 | trim-out clamps to media and to 1 µs |
| A09 | 6 | move, overlap rejection, atomicity, negative start |
| A10 | 9 | cross-track identity, kind incompatibility, unknown track |
| A11 | 5 | delete clip, remove empty track, non-empty refusal |
| A12 | 10 | every AddClip/AddTrack rejection |
| A13 | 9 | each validator rule on a hand-broken document |
| A14 | 14 | undo/redo exactness to the byte |
| A15 | 5 | redo branch invalidation |
| A16 | 6 | refused edits leave no history |
| A17 | 9 | history limit and oldest-first eviction |
| A18 | 9 | snap tolerance in pixels at four zooms |
| A19 | 4 | deterministic tie-breaking |
| A20 | 27 | zoom clamping, round trips, ruler steps, timecode, frame durations |
| A21 | 9 | corrupt/truncated/newer/missing/non-numeric version/invalid loads, file untouched |
| A22 | 8 | offline and changed media warnings |
| A23 | 9 | atomic save, `.bak`, injected failure, unwritable path |
| A24 | 3 | deterministic serialization |
| A25 | 5 | 9×10¹² µs timestamps survive and remain editable |
| A26 | 10 | 1 µs clips, media-end boundary, adjacency, 1 fps canvas |
| A27 | 4 | 300-operation randomized sequence, invariants and atomicity |
| A28 | 9 | sample project validity and `--project-info` |

Regression, all against the freshly built binary (the harness previously defaulted to a stale copy in
`artifacts/clean`; both suites now default to the build output and print the executable they used):

| suite | result |
| --- | --- |
| `tests\validate.ps1` | 23/23 PASS |
| `tests\failure-recovery.ps1` | 9/9 PASS |
| `tests\gui-verify.ps1` | 17/17 PASS (real import, seek, play, trim, export, close) |

Totals: **271 checks, 0 failures.**

## 8. Sample project

`samples/milestone-A.reatl`, generated by `--project-sample` from the real 20 s test clip:

| clip | track | start | source in | duration | end |
| --- | --- | --- | --- | --- | --- |
| c1 `opening` | V1 (0) | 0 µs | 1 000 000 | 4 000 000 | 4 000 000 |
| c2 `after the gap` | V1 (0) | 6 500 000 | 8 000 000 | 3 000 000 | 9 500 000 |
| c3 `overlay` | V2 (1) | 2 000 000 | 500 000 | 2 000 000 | 4 000 000 |

Sequence duration 9 500 000 µs; the 2.5 s hole between c1 and c2 is a real gap, not a zero-length
clip. Because `media/` is generated and git-ignored, a fresh clone opens the sample with a
`media_missing` warning against the test clip until `tests\validate.ps1` has produced it — intended
behaviour for offline media, not a defect.

## 9. Known limitations

- **No UI yet.** Milestone A is the engine: nothing in the window reads these projects, and there is
  no multitrack timeline, preview or export for a sequence. That is Milestone B/C work by design.
- **Milestone A forbids overlaps on a track.** Multi-track layering exists in the model (layers 0..n)
  but overlapping *video* on the same track is rejected until the compositing rules exist.
- **No relink command.** A missing asset is reported with its path; changing the path is a load-time
  concept that needs the UI, so it is deferred.
- **History is in memory only.** Closing the app discards undo history; that matches the design's
  statement that unmodified state is identical after undo/redo, but it is not persistent undo.
- **Normalize mutates the document it is called on.** `ProjectStore.Serialize` clones first, and the
  editor normalizes its own clone; callers must not assume `project.Normalize()` is free of side
  effects.
- **`ReorderTrack` does not cascade to clip `track_id` values.** It moves whole tracks, so ids stay
  correct; moving clips between tracks updates `track_id` (A10 asserts this).
- **Performance is unmeasured at scale.** The suite uses tens of clips; 10 000 clips and 100-entry
  history snapshots are untested.

## 10. Ready for Milestone B?

Yes, with one caveat worth stating plainly. The engine a sequence exporter needs is present and
proven: a validated immutable document, derived duration, ordered tracks, gaps, undo, and atomic
storage. Milestone B adds `FfmpegGraph`/`SequenceExporter` and preview; nothing in Milestone A blocks
it, and AT-01–AT-08 and AT-15/16 from the design are already covered by the cases above (the
sequencing-specific AT-02/03/11/13 remain for B because they assert decoded pixels).

The caveat: `SequenceExporter` should be driven from `TimelineSession.Project` and must not mutate it;
everything in A is written on the assumption that a project instance is a value, and a B-layer that
edits in place would break undo's exactness guarantees.
