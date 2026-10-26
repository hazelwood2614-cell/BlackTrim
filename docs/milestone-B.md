# Milestone B — sequence playback, rendering and export

Starting point: `v0.2.0-mission002-milestone-a`. This milestone makes the timeline *visible and
exportable*: a sequence evaluator, a deterministic FFmpeg render graph for multi-clip, multi-track
compositions, a preview window, and a transactional export. The interface is still deliberately
minimal — the browser/monitor/inspector workspace is Milestone C.

Everything below was measured on this machine with the build in `src/ReaVideoTrim` (ffmpeg 9.0.2,
.NET 10.0.402). Claims not backed by a run are marked as such.

## 1. Phase 0 — stabilising the engine first

### 1.1 `ProjectFile.Normalize()` removed

The Milestone A document exposed `Normalize()`, which mutated the receiver in place. Because
`ProjectStore`, the editor and the test harness all call it, a live session document or a snapshot
held in the undo history could be reordered by an unrelated save. It is now `Normalized()`, a pure
function that returns a normalised copy; every caller was changed, and two checks in the timeline
core suite prove the guarantee:

- `A29.1` — `ProjectFile` has no in-place `Normalize` method (verified by reflection).
- `A29.2`–`A29.13` — normalising a shuffled copy sorts layers, leaves the source document's layer
  values untouched, and a session plus its undo stack are byte-identical after a normalise-while-saving
  round trip.

### 1.2 Benchmark — timeline size versus operation cost

`--benchmark` builds a project of N clips over 10 tracks and times the operations the editor performs,
then reports the process's peak working set and managed heap. Full data: `reports/milestone-b-benchmark.json`.

| Clips | validate | normalize | serialize | save | load | move clip | undo/redo | delete | document | peak working set | managed heap |
|---|---|---|---|---|---|---|---|---|---|---|---|
| 1,000 | 0.16 ms | 0.08 ms | 1.36 ms | 3.58 ms | 10.45 ms | 0.24 ms | ~0 ms | 0.21 ms | 273 KB | 42.6 MB | 4.1 MB |
| 10,000 | 17.83 ms | 1.00 ms | 14.22 ms | 21.76 ms | 103.23 ms | 2.45 ms | ~0 ms | 8.40 ms | 2.73 MB | 96.3 MB | 41.0 MB |

Reading: editing operations stay sub-3 ms at 10,000 clips; the cost is in whole-document validation
and save/load, which is the expected shape for a document that is rewritten atomically. Undo/redo
measure ~0 ms because the history stores snapshots and undo/redo only swaps a reference — the copy
cost is paid by the edit that creates the snapshot, inside `move`/`delete`. No optimisation was done
here; the numbers are recorded so that Milestone C can tell whether a change made things worse.

## 2. Sequence evaluation (`Timeline/SequenceEvaluator.cs`)

`Evaluate(project, atUs)` returns a `FrameComposition`: the frame index, the canvas, and the
contributing layers in **bottom-to-top** order, each carrying the exact source timestamp to read
(`clip.SourceInUs + (atUs - clip.TimelineStartUs)`).

- Video layers: clips that are enabled, on a visible video track, and cover the instant. Ordering is
  by track index, then clip id, so the composition is deterministic.
- Audio layers: clips that are enabled *and* on an unmuted track *and* whose asset has audio — this
  covers both audio taken from a video clip and standalone audio clips, in one list.
- `IsGap` is true when no video layer contributes.
- `FrameIndexAt(atUs)` is integer arithmetic: `atUs * fpsNum / (fpsDen * 1_000_000)`, truncated.
  `FrameStartUs(index)` is its inverse. Both use `Int128` intermediates, so a long timeline at
  1,000,000 µs/… cannot overflow.
- `TotalFrames = FrameIndexAt(project.DurationUs)` — the sequence is truncated to whole frames, and
  `RenderedDurationUs = FrameStartUs(TotalFrames)`. For the fixture (10 s at 30/1) that is exactly 300
  frames / 10.000 s, so no rounding choice is visible; the policy matters for a timeline whose
  duration is not a whole number of frames and is stated here rather than left implicit.
- `Segments(project)` splits the sequence into runs of constant composition. Boundaries are frame
  indices computed from clip edges (ceiling), so every segment spans a whole number of frames.
  Consecutive segments with identical composition are merged, which keeps hidden/muted track edges
  from creating no-op segments in the command line.

Nothing in this file knows about FFmpeg, WinForms or files, and the same functions serve the
evaluator CLI, the exporter, the preview and the tests. That is the independence Milestone C needs.

## 3. Render graph (`Rendering/RenderPlan.cs`, `Rendering/SequenceExporter.cs`)

One project becomes **one** ffmpeg invocation, generated deterministically (no timestamps, no GUIDs,
no dictionary iteration in the argument list; repeated builds produce a byte-identical command line,
which the suite checks).

Per segment *i*:

1. Every contributing lane becomes an input read from its own source offset for the segment's length
   plus two frames of slack: `-ss <source time> -t <read length> -i <asset>`.
2. A black `lavfi` colour source is the base of the segment, trimmed to the segment's frame count.
3. Each video lane is `fps=<num>/<den>,scale=…:force_original_aspect_ratio=decrease:…,format=rgba,
   pad=<canvas>:(ow-iw)/2:(oh-ih)/2:color=0x00000000,setsar=1`, trimmed to the frame count with
   `tpad=stop_mode=clone` so a lane that runs short holds its last frame instead of collapsing.
   `format=rgba` precedes `pad` on purpose: padding a YUV frame with "transparent" silently becomes
   opaque black and would hide the layer underneath.
4. Lanes are composited with `overlay` in track order — higher track index on top — and the result is
   flattened to `yuv420p`.
5. Audio lanes are trimmed to the segment, resampled to 48 kHz stereo, given 5 ms `afade` in/out to
   avoid clicks at cuts, summed with `amix=normalize=0` (a single clip keeps its level), limited, and
   cut to the exact segment length. A segment with nothing audible gets `anullsrc` — real silence,
   not a reused buffer.
6. Segments are joined with `concat=n=…:v=1:a=1`, and the output is encoded as H.264 (configurable
   `-crf`/`-preset`) with AAC at 48 kHz stereo, `-frames:v <total>` and `-t <rendered duration>`.

Consequences that the tests rely on: position comes from concat order and integer frame counts, so a
cut cannot drift; a gap is a real black segment; and the same graph at a smaller canvas is the preview
proxy.

**Refusals rather than silent substitution.** The plan throws `RenderPlanException` with a code for:
invalid project (`invalid_project`), missing media (`media_missing`), an empty timeline
(`empty_timeline`), more than 300 segments (`too_many_segments`), an unknown asset reference
(`unknown_asset`), and any clip whose composition carries an opacity other than 1.0
(`unsupported_effect`). The opacity guard exists because the evaluated layer type has an `Opacity`
field that the project schema does not yet carry: without the guard a future per-clip opacity would be
evaluated, ignored by the graph, and reported as rendered.

## 4. Compositing behaviour, exactly

| Case | Result | Checked by |
|---|---|---|
| Higher visible track over lower | Rendered on top | B15 (green portrait over red, red visible beside it) |
| Transparency of a smaller clip | Lower layer shows through; no black bars punched | B15 |
| Hidden track | Contributes no pixels at all | B17 (15-point grid, no magenta) |
| Hidden **and** muted track | Contributes neither picture nor sound | B08 (evaluator), B23 (2 kHz band) |
| Gap on V1 with footage on V2 | V2 shows; no black | B04, B05 (evaluator) |
| Nothing contributes | Black frame | B18 (mean RGB 0,0,0) |
| Aspect ratio mismatch | Fit + letterbox, never stretched | B16 (centre green, side black) |
| Opacity ≠ 1.0 | Refused (`unsupported_effect`), not ignored | plan guard |

## 5. Audio

- Audio from video clips and standalone audio clips take the same path, aligned by timeline position.
- Mute is per track; the hidden/muted track's 2 kHz tone is 33 dB below the same tone in its own
  source clip (B23), and the residual is AAC leakage, not signal.
- Two audible sources at once are summed, not switched: at 2.4 s both the clip's 440 Hz and the audio
  track's 1000 Hz measure −23.8 dB (B25).
- A gap is silent: the 1000 Hz band sits at −91 dB inside 5.2–5.6 s (B24).
- Alignment is by timestamp, not by offset: the 1000 Hz clip starts at 1.000 s and its band is 29 dB
  lower just before that instant (B26).
- Boundaries get 5 ms fades; the suite does not measure a click, it measures that the tone
  reappears at the right band after the cut.

## 6. Preview (`ProjectPreviewForm`, `Rendering/SequencePreview.cs`, `Rendering/SequencePlayer.cs`)

`--preview-project <file.reatl>` opens the preview directly, and the window also has
**Open project…**, **Play**, **Pause**, a seek bar and a timecode.

Design: the timeline is rendered once into a 960-wide proxy with the *export's own graph*, and the
proxy is played with the single-clip decoder. That is deliberate — a second, hand-written real-time
compositor could disagree with the exporter, and showing the exporter's frames is the only way the
preview can be evidence for what an export will look like. The cost is a preparation delay (2.4 s for
the fixture), which the window reports as `preparing preview…` rather than hiding.

Playback is paced by a wall clock, not by timer ticks. Two defects were found and fixed while
verifying this:

1. **Tick-counted clock.** The first version advanced the playhead by one frame per `Timer` tick
   (20 ms) and read one frame per tick. That ran at whatever rate the timer fired, and because ffmpeg
   pre-buffers, a 1.2 s window advanced ~200 frames. The player now keeps a `Stopwatch`, and each tick
   asks for "the newest frame due at this instant", dropping stale ones (`SequencePlayer`).
2. **Blocking decode on the UI thread.** Reading frames directly on the UI thread froze the window for
   the duration of the wait. Decoding now happens on a background thread into a bounded 3-frame queue;
   the UI only dequeues.

Measured after the fix: `frame 27 → 73 in 1.69 s (27.2 fps)` for a 30 fps project — wall-clock paced,
with start-up and capture overhead inside that figure. The seek bar is a WinForms track bar: dragging
and Home/End work, and the checks drive it with real posted mouse/keyboard messages because the
control's UI Automation `ValuePattern` rejects every `SetValue`.

Screenshots from the verification run: [overlap at 3 s](gui/preview-01-overlap-3s.png),
[gap at 5.5 s](gui/preview-02-gap-5.5s.png), [second clip at 7 s](gui/preview-03-second-clip-7s.png).

## 7. Reliable export

Unchanged in principle from Mission 001.5, extended to sequences: render to a sibling temporary file,
`ffprobe` it back (duration within 1.5 frames, resolution, both streams present), decode the whole file
with no error output, and only then `File.Move(overwrite: true)` onto the destination. Cancellation
kills the process tree and deletes the temporary. Checks: B37 (cancel leaves no output and no partial
file) and B38 (a failed render leaves an existing destination's SHA-256 untouched).

## 8. Test results (this build)

| Suite | Result | Report |
|---|---|---|
| Milestone B sequence (`tests/sequence.ps1`) | **39 / 39 pass** | `reports/sequence.json` |
| Project preview, window-driven (`tests/preview-verify.ps1`) | **11 / 11 pass** | `reports/preview.json` |
| Timeline core, Milestone A (`tests/timeline-core.ps1`) | **235 / 235 pass** | `reports/timeline-core.json` |
| Single-clip video validation (`tests/validate.ps1`) | **23 / 23 pass** | `reports/validation.json` |
| Failure recovery (`tests/failure-recovery.ps1`) | **9 / 9 pass** | `reports/failure-recovery.json` |
| GUI, single-clip window (`tests/gui-verify.ps1`) | **17 / 17 pass** | `reports/gui-validation.json` |

The sequence suite generates its own media (`media/sequence`) — flat colours with a moving marker and
a burned-in frame counter, plus 440/880/1000/1200/2000 Hz tones — builds the fixture project
(`samples/milestone-B-sequence.reatl`; 3 video tracks, 4 video clips, 1 audio track, 2 audio clips, a
2 s gap, a 2 s overlap, a hidden+muted track, four different source resolutions), renders it twice,
and then measures the *decoded result*: PSNR against named source frames, RGB samples at specific
pixels, and band-limited audio levels with a positive control. It does not accept ffmpeg's exit code
as evidence of anything.

Two measurement traps were hit and are now documented in the script, because both had produced
misleading results first: `drawbox` evaluates its time expression once (so a "moving" marker built
that way is static — the fixtures use `overlay` plus `drawtext %{n}`), and limited-range YUV puts
black at Y=16 (so a luma threshold below 8 can never be met by a correct render — black is checked in
RGB after decoding).

## 9. Demonstration output

`samples/demo/milestone-B-multitrack-demo.mp4` is the actual export of the fixture project:
10.000 s, 300 frames, 1920×1080, H.264 + AAC, 388 KB. It is the file the suite rendered and verified,
copied out of the gitignored `media/` tree.

## 10. Known limitations

- **Preview fidelity**: the preview shows a 960-wide proxy, not a live composite at full resolution.
  A real-time compositor is Milestone C work.
- **Preparation delay**: opening a project renders the proxy before playback (2.4 s for this fixture;
  it grows with timeline length and complexity). The proxy is cached by a hash of the project and
  canvas size, so reopening is instant.
- **Preview audio**: silent. The proxy carries audio, but the player decodes video only; audio
  scrubbing/playback is not part of this milestone.
- **One render invocation**: at most 300 segments per export; beyond that the plan refuses with
  `too_many_segments` rather than emitting an unmanageable command line.
- **Compositing**: `overlay` only. No transitions, keyframes, effects, blend modes or per-clip
  opacity (refused, see §3), no per-track gain/pan beyond mute, and one stereo bus at 48 kHz.
- **Frame rates**: the sequence is truncated to whole frames of the canvas rate. Mixed-rate sources
  are conformed with `fps=` (frame duplication/dropping), which is correct for the cut points but is
  not a retiming feature.
- **Timing measurement**: export wall-clock times are from `Stopwatch` around the ffmpeg call
  (2.4 s for the fixture at 1080p, `-preset medium`); no GPU acceleration is used or claimed.
- **Not measured**: memory or CPU during rendering (only during document operations, §1.2); playback
  performance on other machines; behaviour with HDR or >8-bit sources.

## 11. What would close the gaps

A real-time compositor behind the same evaluator (Milestone C), audio playback with a shared clock,
per-clip opacity and transform in the schema plus the corresponding graph nodes, and a chunked
renderer for long sequences. None of these change the evaluator's contract, which is why it was kept
free of FFmpeg types.

## 12. Checkpoint

Git tag `v0.2.1-mission002-milestone-b` on the commit that contains this document, the Milestone B
sources and the reports above. The Milestone A tag `v0.2.0-mission002-milestone-a` and the Mission 001.5
tags and backup are untouched.
