# Mission 004A — Real-time preview performance

Baseline: `v0.4.0-mission003-preview-fidelity` (`b3a57da`).
Branch: `feature/mission004a-preview-performance`.

The program monitor played at about **8 fps**. This mission measured where the time actually went,
replaced the part that was measured as the bottleneck, and took playback to **28.3 fps in the real
window** while keeping the picture pixel-identical to what it showed before.

---

## 1. What was measured before anything changed

Two things had to be true before optimising: the numbers had to come from the code the window runs,
and they had to be per stage, because "the preview is slow" is not a finding.

New instrumented modes were added for it, and they stay in the product as diagnostics:

| Command | What it measures |
| --- | --- |
| `--preview-profile <project>` | one preview frame, stage by stage, at 480p/720p/1080p, cold and cached; process-spawn baseline; hardware-decode comparison; CPU, working set, managed allocations |
| `--preview-playback <project>` | end-to-end playback through the real consumer path: frames shown, dropped, starved, lag, reader/consumer cost per frame, and (with `--speed 4`) decode capacity |
| `--preview-plan <project>` | the exact ffmpeg invocation the playback path builds |
| `--preview-live-frame <project>` | one frame from the playback decoder, saved as PNG (used by the parity suite) |

Fixtures: `tools/make-perf-fixtures.ps1` generates detailed 1080p sources (`testsrc2`, `mandelbrot`)
and four projects in `samples/mission4/`. The Milestone 3 fixtures are flat colours and are almost free
to decode, so they would have understated a real 1080p frame.

### The profile (single 1080p layer, 12 frames, cold)

| Stage | 480p | 720p | 1080p |
| --- | --- | --- | --- |
| total, median | 177.3 ms | 175.6 ms | **177.6 ms** |
| decode (wall) | 119.1 | 115.4 | 115.1 |
| … process start | 3.1 | 3.0 | 3.0 |
| … first frame (start-up + seek + decode + scale) | 97.0 | 95.3 | 92.9 |
| … pipe (raw pixels) | 18.3 | 16.4 | 17.3 |
| BGRA → bitmap | 0.6 | 0.7 | 1.8 |
| GDI composite | 1.5 | 3.1 | **7.1** |
| sequence evaluate | 0.1 | 0.0 | 0.0 |
| effective | 8.0 fps | 8.4 fps | 8.2 fps |

Three conclusions, each of which changed the plan:

1. **The bottleneck was the per-frame process, not the work inside it.** 115 of the 122 ms mean was
   decoding, and 93 ms of that was the first frame: starting ffmpeg, seeking, and decoding from the
   previous keyframe. Compositing was 7.1 ms and the bitmap conversion 1.8 ms — optimising those would
   have moved 8 fps to 8.5 fps.
2. **Preview resolution barely mattered.** 480p (125.6 ms) and 1080p (122.2 ms) cost the same, because
   the source is decoded at its own size and the cost is dominated by start-up and seeking. Decoding
   smaller cannot fix a seek. This is the opposite of the assumed fix, so it was measured rather than
   reasoned about.
3. **Hardware decoding was slower, not faster.** Same frames, same output size, per grab:

   | method | median | usable |
   | --- | --- | --- |
   | software | **172.8 ms** | yes |
   | cuda | 365.2 ms | yes (pixels matched) |
   | d3d11va | 497.6 ms | yes (pixels matched) |
   | dxva2 | 539.3 ms | yes (pixels matched) |
   | qsv | — | no frame decoded |

   Device initialisation inside a freshly started process costs more than it saves, and every frame
   would download the surface back to system memory anyway. Hardware acceleration is therefore **not**
   used. The comparison stays in `--preview-profile` so a future architecture that keeps a decoder alive
   can re-measure it; the software path is the fallback and the default.

---

## 2. The change: play the timeline through the export's graph

`RenderPlanBuilder` already turns a project into one deterministic ffmpeg graph per segment — the same
placements, the same overlay order, the same trims that the export uses. Measured on its own, that graph
delivers **110 fps at 1920x1080** for two 1080p layers (180 frames in 1.63 s).

So playback now runs that graph:

* `RenderPlanMode.PreviewRange` + `RenderPlanBuilder.BuildPreviewRange` build the graph for a run of
  frames starting at the playhead, at the size the monitor draws, ending in raw `bgra` on stdout.
* `LivePreview` owns the process, reads frames on one background thread into a **bounded queue of three**
  with a **pool of recycled buffers**, and returns the newest frame that is not ahead of the clock.
  Frames that arrive late are dropped rather than queued.
* The still-frame compositor (`TimelinePreview`) stays for scrubbing and for the paused picture: a 7 ms
  on-demand frame beats a graph that must start and seek. It is also the fallback if the graph refuses
  the project.

### A parity bug the tests caught

The first version of the range skipped the frames before the playhead by moving each input's `-ss`
forward. That is faster, and it is wrong: for a source whose frame rate differs from the canvas (the
480x640 portrait is 25 fps on a 30 fps timeline) the `fps` conversion then starts from a different
phase, and a moving pattern in that layer landed about one source frame away from where the export puts
it. The layer's edges were still in the right place and the probes still passed, so nothing structural
noticed — the pixel score did: **27.96 dB against the export where the still path measured 35.56**.

The fix is to drop those frames by **frame count** inside the graph (`trim=start_frame=…`), which is
exactly how the export places frames. The cost is decoding the skipped frames to reach the playhead;
that is visible in the start-up numbers below and is reported rather than hidden. With it, the playback
frame is **pixel-identical to the still composite** (99 dB, i.e. no difference) and both measure
35.56 dB against the encoded export.

---

## 3. Frame delivery

| Change | Why, measured |
| --- | --- |
| One graph process per playback run instead of one ffmpeg per layer per frame | 93 ms of the old 177 ms was start-up and seek |
| Bounded queue (3 frames) pacing the decoder | an unthrottled reader raced through the range and held bitmaps nobody displayed |
| Buffer pool (7 buffers), reused per frame | removes an 8.3 MB allocation per frame at 1080p |
| Drop-late selection against the clock | a slow moment costs picture quality, not audio sync |
| Transport timer 33 ms → 16 ms | WinForms timers fire on the ~15.6 ms system tick, so a 33 ms interval landed late often enough to miss the due frame: **59 dropped frames in 7 s**. At 16 ms the same run dropped **6** |
| Worker drain of the decoder's stderr from the moment it starts | reading stderr only after stdout deadlocked whenever a failing decode wrote more than a pipe buffer — this cost the investigation an afternoon and is now bounded by a read deadline that also kills a wedged decoder |

---

## 4. Results

### Playback, measured through the shipped consumer path

| Case | fps shown | dropped | starved | lag median / p95 | start-up | convert per frame |
| --- | --- | --- | --- | --- | --- | --- |
| single 1080p → 1280x720 | **29.1** | 4 | 4 | −2.3 / 14.7 ms | 282 ms | 1.42 ms |
| single 1080p → 1920x1080 | **28.8** | 5 | 5 | −1.6 / 15.4 ms | 317 ms | 3.05 ms |
| two-layer 1080p → 854x480 | **28.5** | 6 | 6 | −2.3 / 14.7 ms | 332 ms | 0.71 ms |
| two-layer 1080p → 1280x720 | **28.5** | 6 | 6 | −2.0 / 15.0 ms | 329 ms | 1.43 ms |
| two-layer 1080p → 1920x1080 | **28.3** | 7 | 7 | −1.0 / 15.7 ms | 368 ms | 3.07 ms |
| mixed 1080p + portrait → 720p | **28.5** | 6 | 6 | −2.0 / 15.0 ms | 335 ms | 1.40 ms |

A real-time consumer cannot display more than the timeline's 30 frames per second, so 28.3 fps is
94 % of the ceiling; the remainder is the occasional late timer tick, counted as a dropped frame. Lag is
reported separately from the first frame, which is necessarily late while the graph starts (that is the
start-up figure).

### Capacity (playhead moved at 4× to force the decoder past real time)

| Case | capacity | headroom | read / convert per frame |
| --- | --- | --- | --- |
| single 1080p → 1920x1080 | 73.5 fps | 2.4× real time | 13.7 / 4.5 ms |
| two-layer 1080p → 1280x720 | 90 fps | 3.0× | 8.9 / 2.6 ms |
| two-layer 1080p → 1920x1080 | 60 fps | 2.0× | 16.6 / 5.2 ms |

### The path this replaced, measured on the same build and fixtures

| Case | canvas | display size |
| --- | --- | --- |
| single 1080p | 168.0 ms (6.0 fps) | 134.3 ms (7.4 fps) |
| two-layer 1080p | 218.5 ms (4.6 fps) | 168.7 ms (5.9 fps) |
| mixed | 196.6 ms (5.1 fps) | 149.9 ms (6.7 fps) |

### In the real window

`tests/mission003.ps1`, same fixture, same machine, before and after:

| | frames / time | fps | dropped |
| --- | --- | --- | --- |
| before (`v0.4.0`) | 73 in 8.8 s | 8.3 | not reported at the time |
| after | **209 in 7.4 s** | **28.3** | 6 (5 starved) |

---

## 5. Correctness: preview/export parity and audio

`tests/preview-parity.ps1` now also decodes frames **from the playback path** (`--preview-live-frame`)
and compares them with the rendered export, in addition to the still path:

* 25 checks pass, 0 fail.
* L01–L11: the playback frames match the export's composition in every case — single layer, two
  overlapping layers, portrait overlay with transparent margins, hidden upper track, both sides of a
  cut, and a real gap — at ≥ 32 dB and SSIM ≥ 0.90 with identical structural probes.
* L12: frame alignment on moving footage. The playback frame at index N scores highest against export
  frame N (and not N±1) at three probe positions, so the range graph lands on the same frame the export
  does.
* Measured directly: playback frame vs still composite = **99 dB** (no difference), both
  **35.56 dB** against the encoded export, which is encoder loss.

Audio sync is unchanged, because playback still uses the audio device as the clock and the picture
follows it: `tests/preview-audio.ps1` passes 6/6 with **best envelope lag 0 Windows, mean deviation
0.02 dB** over 342 windows, gap silence and mute behaviour intact.

---

## 6. Limitations, measured

* **Start-up before the first playback frame was 282–368 ms** at these sizes. It grows with how far
  into a segment playback starts, because the exact-range fix decodes the frames before the playhead:
  measured 278 ms at 0 s and 690 ms at 4 s on the two-layer fixture. A seek during playback shows a
  still frame immediately (the compositor path) so the picture does not freeze on nothing.
* **Seek latency in the application**: still frame median 574 ms / p95 636 ms, playback restart median
  603 ms / p95 677 ms on two-layer 1080p, over eight random positions (this includes the application's
  own start-up and project load for a one-shot command).
* **1080p leaves about 2× headroom, not 4×.** A 4K canvas would not be real-time on this machine with
  this architecture; the measured ceiling is 60 fps at 1920x1080 with two layers.
* **Each displayed frame is copied once** from the decoder's buffer into a GDI+ bitmap: 3.0 ms at
  1080p, 1.4 ms at 720p. Removing it means handing the monitor a bitmap over the reused buffer, which
  needs an ownership protocol; it is the next smallest change if 4K preview is wanted.
* **Editing during playback restarts the range graph** at the playhead, so the picture follows the edit
  rather than showing the old cut. The restart costs the start-up figure above.
* **Scrubbing still uses the still-frame compositor**, which is the 6 fps path — that is deliberate:
  a drag wants one frame now, not a graph.
* **No GPU compositing and no hardware decode.** Both were considered and the hardware path measured
  slower (section 1), so the software path is the supported one.

---

## 7. Regression

`tests/regression.ps1` built once and ran every suite against that build; the assembly hash was
recorded before and after and did not change (`E13D748CFC776EBC…`), so all twelve ran against the same
code.

| suite | result | time |
| --- | --- | --- |
| timeline-core | PASS (235 checks) | 3.3 s |
| validate | PASS | 33.6 s |
| sequence | PASS | 74.0 s |
| preview-parity | PASS (25 checks, incl. 12 playback-path) | 143.0 s |
| preview-audio | PASS (6 checks) | 39.3 s |
| **preview-performance** | **PASS (13 checks)** | 66.8 s |
| desktop-health | PASS (8 checks) | 6.8 s |
| preview-verify | PASS | 19.5 s |
| gui-verify | PASS | 40.7 s |
| failure-recovery | PASS | 28.4 s |
| milestone-c | PASS (7 steps) | 223.6 s |
| mission003 | PASS (8 checks) | 86.0 s |

**12/12 suites passed, 0 failed.** The Mission 003 acceptance run measured playback through the real
window in the same pass: **228 frames in 8.1 s (28.1 fps), 8 dropped, 6 starved**.

Screenshots from that run: `docs/workspace/ws-13-seek-*.png` (the monitor compositing V1+V2 at three
positions) and `docs/workspace/ws-14-final.png` (the whole workspace). Note that the separate
`ws-15-window-*.png` captures are full-screen grabs taken while another window was in front, so they
show that window rather than the editor; the checks that matter in that step read the captured band and
UI Automation, and passed. This is a pre-existing capture-method limitation in `mission003.ps1`, not
something this mission changed.

## 8. Reproducing

```powershell
# fixtures (generated, not committed: media/ is ignored)
powershell -ExecutionPolicy Bypass -File tools\make-perf-fixtures.ps1

# the profile that decided the design (per stage, per size, hardware comparison)
src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe --preview-profile `
    samples\mission4\perf-single-1080p.reatl --frames 12 --report reports\mission004a\profile.json

# playback through the shipped consumer path, and its capacity
... --preview-playback samples\mission4\perf-two-layer-1080p.reatl --seconds 4 --size 1920x1080
... --preview-playback samples\mission4\perf-two-layer-1080p.reatl --seconds 2 --tick-ms 1 --speed 4 --size 1920x1080

# the acceptance suite, the parity suite (including the playback path), and the audio suite
powershell -ExecutionPolicy Bypass -File tests\preview-performance.ps1
powershell -ExecutionPolicy Bypass -File tests\preview-parity.ps1
powershell -ExecutionPolicy Bypass -File tests\preview-audio.ps1

# everything, in one run against one build
powershell -ExecutionPolicy Bypass -File tests\regression.ps1
```

Reports land in `reports/mission004a/` (performance, profile, plans) and `reports/` (regression,
preview-parity, preview-audio).

## 9. Files

| File | Change |
| --- | --- |
| `src/ReaVideoTrim/Rendering/LivePreview.cs` | new: the playback decoder, bounded queue, drop-late selection, metrics |
| `src/ReaVideoTrim/Rendering/RenderPlan.cs` | `PreviewRange` mode, `BuildPreviewRange`, frame-count skip, raw BGRA output |
| `src/ReaVideoTrim/Rendering/FrameStages.cs` | new: per-frame stage timings |
| `src/ReaVideoTrim/FrameSource.cs` | stage instrumentation, shared BGRA conversion, bounded pipe read, stderr drained from start |
| `src/ReaVideoTrim/Ui/TimelinePreview.cs` | stage instrumentation; unchanged compositing |
| `src/ReaVideoTrim/Ui/WorkspaceForm.cs` | playback through `LivePreview`, restart on seek/edit, 16 ms transport clock, richer status |
| `src/ReaVideoTrim/CommandLine.cs` | `--preview-profile`, `--preview-playback`, `--preview-plan`, `--preview-live-frame` |
| `tools/make-perf-fixtures.ps1` | new: 1080p fixtures and projects |
| `tests/preview-performance.ps1` | new suite (13 checks) |
| `tests/preview-parity.ps1` | playback-path parity and frame-alignment checks (12 new) |
| `tests/regression.ps1` | runs the new suite with the others |
