# Mission 002 — multitrack timeline: architecture and acceptance tests

**Status: Milestone A implemented.** The timeline document, editing engine, undo/redo, snapping and
persistence described here now exist; see [milestone-A.md](milestone-A.md) for the format as built,
the behaviours verified, and the three places it deliberately differs from this sketch (clip source
range stored as in + duration, `locked`/`hidden` present from the start, snapshot-based undo).
Milestones B and C remain design-only.

## 0. Scope

In scope (the requested feature list, nothing more):

multiple video clips · multiple tracks · timeline gaps · clip movement · trim handles · splitting ·
snapping · timeline zoom · project save and load · exporting the complete sequence.

Deliberately **out of scope** for Mission 002, to keep the milestone falsifiable:

| not doing | why | when |
| --- | --- | --- |
| undo/redo | the requested list does not include it, but an editor without it is hostile. Recommend it as Mission 002.5, first item, once the timeline maths is proven. | next mission |
| transitions, filters, titles, keyframes, speed ramps | CapCut features beyond the requested workflow | not scheduled |
| audio mixing beyond per-track gain and mute | needs the audio engine work that follows undo | not scheduled |
| effects preview compositing (blend modes, opacity) | gaps/video-only composition first | not scheduled |
| GPU-accelerated export | correctness before speed | measured in Mission 003 |
| CapCut project import | would mean modelling their schema; explicitly forbidden | never |

## 1. Data model — the contract everything else depends on

All timeline times are **integer microseconds** (`long`). No `double` ever touches a timeline value;
seconds exist only at the ffmpeg boundary and in labels. One frame at 30 fps is 33 333 µs, so
rounding is visible — integers make rounding decisions explicit and reproducible.

```
Project (schema_version 1, *.reatl, UTF-8 JSON)
  id, name, created_utc, modified_utc
  canvas: { width, height, fps_num, fps_den }      // default 1920x1080, 30/1
  assets[]: { id, path, size, mtime_ticks,        // identity for relink detection
              duration_us, width, height, fps, has_audio, audio_channels }
  tracks[]: { id, name, kind: "video", index,     // index 0 = bottom
              muted, locked }
  clips[]:  { id, track_id, asset_id,
              source_in_us, source_out_us,        // half-open [in, out) in the asset
              timeline_start_us }                 // where in the sequence it sits
```

Example:

```json
{
  "schema_version": 1,
  "id": "6f1c...",
  "name": "demo",
  "canvas": { "width": 1920, "height": 1080, "fps_num": 30, "fps_den": 1 },
  "assets": [ { "id": "a1", "path": "C:\\...\\clipA_10s.mp4", "size": 512340,
                "mtime_ticks": 638000000000000000, "duration_us": 10000000,
                "width": 1280, "height": 720, "fps": 30.0, "has_audio": true,
                "audio_channels": 2 } ],
  "tracks": [ { "id": "t0", "name": "V1", "kind": "video", "index": 0, "muted": false, "locked": false } ],
  "clips":  [ { "id": "c1", "track_id": "t0", "asset_id": "a1",
                "source_in_us": 1000000, "source_out_us": 6500000,
                "timeline_start_us": 0 } ]
}
```

Invariants enforced on load, on every edit, and before export. A violation is an error, never a
silent clamp:

1. `source_in_us >= 0`, `source_out_us > source_in_us`, `source_out_us <= asset.duration_us`.
2. `timeline_start_us >= 0`.
3. Clips on one track never overlap: sorted by `timeline_start_us`, each clip's
   `timeline_start_us + (source_out - source_in) <=` the next clip's start.
4. Gaps are the absence of clips — nothing is stored to represent one.
5. `sequence_duration_us = max(timeline_start + length)` over all clips, 0 when empty.

`Project.Validate()` returns a list of `(clip_id, rule, message)`; the UI shows them and refuses to
save an invalid project.

## 2. Module layout and reuse boundary

New code lives in these files; existing verified files are reused unchanged where the table says so.

| new file | responsibility | reuses |
| --- | --- | --- |
| `src/ReaVideoTrim/Project/ProjectModels.cs` | the records above, `Validate()`, µs/time-code helpers | — |
| `src/ReaVideoTrim/Project/ProjectStore.cs` | atomic save (temp + `File.Move`), load with schema check, `.bak` rotation, relink list for missing assets | `JsonOpts` |
| `src/ReaVideoTrim/Editing/TimelineEditor.cs` | **all** edit maths: move, trim in/out, split, delete, insert; returns a new immutable timeline snapshot or a rejection reason | — |
| `src/ReaVideoTrim/Editing/SnapEngine.cs` | snapping candidates and nearest-target selection | — |
| `src/ReaVideoTrim/Export/SequenceExporter.cs` | builds and runs the ffmpeg graph for a whole sequence | `FfmpegLocator`, `MediaProbe`, the temp-file/atomic-replace, progress and cancellation patterns proven in `TrimExporter` |
| `src/ReaVideoTrim/Export/FfmpegGraph.cs` | pure string builder: timeline + assets → `filter_complex` and argument list, unit-testable without ffmpeg | — |
| `src/ReaVideoTrim/Ui/TimelineControl.cs` | owner-drawn timeline: ruler, tracks, clips, handles, playhead, zoom, scroll, hit-testing | existing `TimelineStrip` drawing code as the starting point |
| `src/ReaVideoTrim/Ui/ProjectPanel.cs` | New/Open/Save, asset list, track list, numeric inspector | — |
| `src/ReaVideoTrim/Preview/SequencePreview.cs` | frame for the playhead, gap → black, playback across clip boundaries | `FrameSource` (`GrabFrame`, streaming `-re` playback) |
| `src/ReaVideoTrim/Preview/ThumbnailCache.cs` | clip thumbnails on disk, keyed by path+size+mtime | `FrameSource.GrabFrame(thumbnailWidth: 160)` |
| `tests/lib/media-checks.ps1` | extracted `Get-Psnr`, probe and duration helpers | lifted from `tests/validate.ps1` so both suites share one implementation |

Unchanged and still authoritative: `MediaProbe`, `FrameSource`, `FfmpegLocator`, `Hashing`,
`ExportSettings`/`ExportResult` shape, `CommandLine` dispatch, `MainForm` shell, and the whole
`tests/` harness style (one JSON report, PASS/FAIL rows, exit code).

`TimelineEditor` is deliberately pure: no UI, no files, no ffmpeg. That makes the expensive-to-debug
parts (split arithmetic, overlap rules, snapping) testable in milliseconds, and keeps the GUI
automation focused on wiring rather than maths.

## 3. Editing semantics (exact, because this is where editors disagree)

- **Move**: a clip dragged horizontally keeps its `source_in/out` and changes only
  `timeline_start_us`, snapped, clamped to `>= 0`. If the destination overlaps another clip on the
  same track the move is **rejected** with the conflicting clip named — no ripple, no overwrite.
  (Ripple is a different product decision; not smuggled in.)
- **Trim in**: changes `source_in_us` and `timeline_start_us` together, so the visible material stays
  put on screen while the head is removed. Clamped to `>= 0` and to
  `source_out_us - one_frame`.
- **Trim out**: changes `source_out_us` only. Clamped to `<= asset.duration_us`.
- **Split** at playhead `p`: only where `timeline_start < p < timeline_end`. Produces
  `A = [in, in + (p - start))` and `B = [in + (p - start), out)` with `B.timeline_start = p`.
  Total sequence duration is unchanged — asserted by test AT-04.
- **Delete**: removes the clip, leaving a gap (duration shrinks only if it was the last clip).
- **Snap targets**: every clip edge on the dragged clip's track, every clip edge on adjacent tracks,
  the playhead, sequence start `0`, sequence end. Tolerance is `8 px` converted to µs through the
  current zoom (`8 * 1e6 / pixels_per_second`), so snapping feels identical at every zoom level.
  Holding Alt suppresses snapping.
- **Zoom**: `pixels_per_second` in `[2, 600]`, wheel with Ctrl zooms around the cursor, wheel alone
  scrolls, `Home`/`End` jump, `0` fits the sequence to the window. Ruler ticks follow a
  1-2-5×10ⁿ ladder chosen from the current scale, labelled `mm:ss.mmm` under 10 s/px and
  `mm:ss` above.

## 4. Export

Single command build, no intermediate files, always re-encoded (stream copy cannot honour µs cuts):

```
ffmpeg -hide_banner -nostdin -y
  [-ss <source_in_s> -t <clip_len_s> -i <asset>] × N        (input-side seek: fast and accurate for re-encode)
  [-f lavfi -t <gap_len_s> -i anullsrc=r=48000:cl=stereo] × gaps
  -filter_complex
     per clip:  [i:v]trim=start=0:end=<len>,setpts=PTS-STARTPTS,
                scale=<W>:<H>:force_original_aspect_ratio=decrease,
                pad=<W>:<H>:(ow-iw)/2:(oh-ih)/2,setsar=1,fps=<fps>[vK];
                [i:a]atrim=0:<len>,asetpts=PTS-STARTPTS,aresample=48000,
                aformat=sample_fmts=fltp:channel_layouts=stereo[aK];
     asset without audio:  anullsrc of <len> as [aK]
     gaps:                  color=black of <len> as [vK] (plus anullsrc audio)
     all tracks in timeline order: concat=n=<segments>:v=1:a=1[vout][aout]
  -map [vout] -map [aout]
  -c:v libx264 -preset medium -crf 20 -pix_fmt yuv420p -r <fps> -vsync cfr
  -c:a aac -b:a 192k -ar 48000 -ac 2
  -movflags +faststart -progress pipe:1 -nostats
  <out>.partial-<rand>.mp4   →  atomically moved to <out> on success
```

Rules that make the output verifiable:

- Every segment is padded to exactly its timeline length, so `concat` output duration equals
  `sequence_duration_us` to within one frame regardless of source fps.
- Multi-track (Milestone C) adds, per track above the first, an `overlay` chain
  (`[base][vK]overlay=shortest=0`) ordered bottom→top, each track's video pre-padded to
  `[0, track_length)` with black so overlays stay time-aligned; audio is `amix` with per-track gain.
- Cancellation kills the process tree and deletes only the `.partial-*` file — the destination is
  never touched (the atomic-output guarantee already proven in Mission 001.5).
- Progress = `out_time_us / sequence_duration_us`.
- Preview and export share the same segment-length arithmetic; a test asserts export duration equals
  preview-reported duration within one frame.

Known limits, stated up front: sources with a different fps are resampled to the canvas fps (so a
29.97 source on a 30 fps canvas drifts by <1 frame over 30 min but is not frame-identical to the
source); VFR phone recordings are treated as CFR at their reported average rate; audio is resampled
to 48 kHz stereo, so 5.1 sources are downmixed.

## 5. Persistence

- Default folder `%LOCALAPPDATA%\REA Video Trim\projects\`, extension `.reatl`, one JSON file per
  project. `README.md` documents it; no registry writes anywhere.
- Save: write `name.reatl.tmp`, flush, `File.Move(tmp, name.reatl, overwrite: true)`, previous file
  kept as `name.reatl.bak`. Autosave on a 60 s timer and on window close when dirty; autosave never
  overwrites the user's manual save — it writes `name.autosave.reatl`.
- Load: schema check first (`schema_version > 1` → "saved by a newer version", refuse, do not
  modify), then invariants, then a relink list for assets whose `path`/`size`/`mtime` disagree. A
  corrupt file is never overwritten.
- Recent projects: last 10 paths in `settings.json` next to the projects folder.

## 6. Test media (deterministic, generated by the test script)

| file | content | purpose |
| --- | --- | --- |
| `media/clipA_10s.mp4` | 1280x720 @30, red field, `FRAME %{n}` burned in, 440 Hz tone | primary clip, boundary identification via PSNR |
| `media/clipB_8s.mp4` | 1280x720 @30, blue field, counter, 880 Hz tone | second clip, proves ordering |
| `media/clipC_6s.mp4` | 640x360 @25, green field, counter, **no audio** | scaling/padding + anullsrc path |

The burned-in counter is the existing harness convention (`tests/validate.ps1` line 163), so
frame-content assertions reuse `Get-Psnr` rather than inventing pixel matching.

## 7. Acceptance tests

Every row is automated. `MT` = multitrack suite (`tests/multitrack-verify.ps1`), `GUI` = extended
`tests/gui-verify.ps1`. Tolerance `±1 frame` = 33 333 µs at 30 fps.

| id | test | pass condition | how |
| --- | --- | --- | --- |
| AT-01 | save → load round-trip | reloaded project is byte-identical after re-serialisation; every µs value equal | `--project-info` on both, diff |
| AT-02 | two clips, no gap, one track | export duration = sum of lengths ±1 frame; frame at 0.5·lenA is clip A (PSNR ≥ 30 vs A source), frame at lenA+0.5 is B | ffprobe + `--grab` + PSNR |
| AT-03 | clip moved later leaves a gap | duration = `start_B + lenB`; the 0.2 s inside the gap is black (mean luma < 8/255) | ffprobe + frame grab |
| AT-04 | split at 3.0 s of a 0→5 s clip | 2 clips, `A.out == A.start + 3.0 s`, `B.start == 3.0 s`, `B.in == A.in + 3.0 s`, sequence duration unchanged to the µs | `--project-info` JSON |
| AT-05 | trim-in on clip A by +1.0 s | `in += 1.0 s`, `start += 1.0 s`, duration −1.0 s, first frame matches source at `old_in + 1.0 s` | JSON + PSNR |
| AT-06 | trim-out clamped | trimming past `asset.duration_us` stops at the asset duration, no error state | JSON |
| AT-07 | overlap rejected | moving B onto A leaves the project unchanged and reports the conflicting clip id | JSON + rejection |
| AT-08 | snapping | a clip dragged to within 5 px of a neighbour edge lands exactly on it (µs equal); at 20 px it does not | `--snap-test` helper on `SnapEngine` |
| AT-09 | zoom range | `pixels_per_second` clamps to `[2, 600]`; `0` fits the sequence; round-trip zoom in/out returns the same scale | GUI |
| AT-10 | clip move across tracks | move B from V1 to V2: `track_id` changes, timeline fields unchanged, export still duration-correct | JSON + export |
| AT-11 | two tracks, overlapping in time | top track wins on screen (PSNR ≥ 30 vs top clip), duration = max track end | ffprobe + PSNR |
| AT-12 | silent source | clip C alone exports with an AAC track present and no error; audio is silent (max volume < −50 dB) | ffprobe + `volumedetect` |
| AT-13 | mixed canvas | 640x360 source on a 1920x1080 canvas is letterboxed, not stretched: pixel aspect and border check | frame grab |
| AT-14 | export cancellation | cancel at ~50%: no output file, no `.partial-*` left, exit code non-zero, existing destination untouched | file listing + report |
| AT-15 | missing media | load a project whose asset was moved: error names the asset and the path, no crash, no overwrite | JSON error |
| AT-16 | corrupt project | truncated JSON: refused with a message, file left byte-identical | hash before/after |
| AT-17 | interactive GUI pass | launch, create project, import 2 clips, place both, seek, split, trim handle drag, zoom, save, reopen, export; window screenshot at each step; app responsive (window answers `WM_NULL` within 200 ms after each step) | GUI automation, posted messages |
| AT-18 | no regression | the full Mission 001 suite (`tests/validate.ps1` + `tests/failure-recovery.ps1`) still passes unchanged | existing suites |

Frame-accuracy at cut boundaries is the meaning of "correct" here, so AT-02/03/05/11 compare actual
decoded pixels against the source frames they must come from — not just durations.

## 8. Milestones inside Mission 002

| milestone | deliverable | gate |
| --- | --- | --- |
| **A — model + maths** | `ProjectModels`, `ProjectStore`, `TimelineEditor`, `SnapEngine`; CLI `--project-info` / `--edit` / `--snap-test` | AT-01, 04, 05, 06, 07, 08, 15, 16 |
| **B — single-track export + preview** | `FfmpegGraph`, `SequenceExporter`, `SequencePreview`, thumbnails; UI: track list, clip list, preview | AT-02, 03, 12, 13, 14, 18 |
| **C — full timeline UI + multi-track** | `TimelineControl` (drag, handles, ruler, zoom, snapping), multi-track overlay/amix export | AT-09, 10, 11, 17 |

Each milestone ends with a commit, a JSON report under `reports/`, and the suite green before the
next begins. Any gate failure stops the milestone — no partial green.

## 9. Risks and how they are bounded

| risk | mitigation |
| --- | --- |
| `concat` duration drift with odd fps | every segment pre-padded to its exact µs length, `-vsync cfr`, AT-02 measures it |
| long sequences blow up the filter graph | Milestone B caps the graph at 200 segments and says so in the UI; beyond that, Milestone 003 adds segment-level export + concat |
| preview can diverge from export | preview and export share `FfmpegGraph`'s duration arithmetic; AT-02 asserts both agree |
| GUI automation fragility (already bitten once: shell dialogs) | editing is driven through the numeric inspector and posted messages, not shell dialogs; import uses the file path text field proven in Mission 001.5 |
| scope creep | the table in §0 is the contract; anything outside it waits |
