# Mission 004A — Real-time preview performance

Baseline: `v0.4.0-mission003-preview-fidelity` (`b3a57da`).
Branch: `feature/mission004a-preview-performance`. Checkpoint: `v0.4.1-mission004a-real-time-preview`.
All numbers and screenshots in this document come from one assembly,
`AD619E4B0ED889DFA19180D579DDB11716C6E6E2D3A8704152660D3B323D9236` (section 7).

The program monitor played at about **8 fps**. This mission measured where the time actually went,
replaced the part that was measured as the bottleneck, and took playback to **27.3–28.3 fps in the real
window** (measured through the shipped window, not a proxy) while keeping the picture pixel-identical to
what it showed before.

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

### A defect the GUI pass found at the end of the sequence

Driving the real window through a full playback run (the 6 s fixture, played to the end) surfaced a
message that had nothing to do with performance but was wrong all the same: after every run the status
bar read

```
paused at 00:06.000  |  audio 112 ms  |  still-frame preview: frame 180 is outside the sequence (0..179)
```

When playback runs off the end, the playhead is parked on the sequence duration, which is the start of a
frame that does not exist (180 of 180). Restarting the decoder there, and asking the still compositor for
that instant, both correctly refused — and the refusal was reported as a warning at a completely normal
end state. `WorkspaceForm.MonitorAtUs()` now answers "the last frame" for that instant, and a seek that
lands on the duration no longer restarts a decoder that has nothing to decode. The status after a
completed run is `paused at 00:06.000  |  audio 112 ms`, verified through the same exploded window.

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

### Before and after, at the three preview sizes the mission asked for

The "before" column is the path that shipped in `v0.4.0`: one ffmpeg per layer per frame, composited in
GDI by `TimelinePreview`. It is measured two ways, because machine load moves these numbers: the
pre-change profile (`reports/mission004a/profile-before-single.json`, 19:24) and the same path on the
shipped build (`still_compositing` in `reports/mission004a/performance.json`, 21:40). Both are shown so
the comparison does not rest on one lucky run.

| Case | before, per frame (pre-change profile) | before, per frame (shipped build) | after |
| --- | --- | --- | --- |
| single 1080p, canvas 1920x1080 | 122.2 ms mean / 177.6 ms median = **8.2 / 5.6 fps** | 143.3 ms = **7.0 fps** | **29.1 fps** at 1920x1080 |
| single 1080p, 720p preview | 118.6 ms mean / 175.6 ms median = **8.4 / 5.7 fps** | 116.9 ms = **8.6 fps** | **29.1 fps** at 1280x720 |
| single 1080p, 480p preview | 125.6 ms mean / 177.3 ms median = **8.0 / 5.6 fps** | — | 28.5 fps at 854x480 (two-layer case; the consumer path shows the same rate at every size) |
| two-layer 1080p, canvas | 218.5 ms = **4.6 fps** | 212.4 ms = **4.7 fps** | **28.3 fps** at 1920x1080 |
| two-layer 1080p, 720p / 480p preview | 168.7 ms = **5.9 fps** (display size) | 163.8 ms = **6.1 fps** (display size) | **28.0 / 28.5 fps** |
| mixed 1080p + portrait | 196.6 ms = **5.1 fps** | 187.0 ms = **5.3 fps** | **28.5 fps** at 1280x720 |

Two things are worth reading off it. The old path's frame rate barely moved with preview size — 480p and
1080p cost the same 120–125 ms — which is why "decode smaller" could not have worked. And its per-frame
cost is bimodal: a frame it has already composited is nearly free (a bitmap cache hit), a new one pays a
process start, so the mean (8.2 fps) flatters it and the median (5.6 fps) is what a moving picture gets.
The measured rate through the real consumer loop was **8.3 fps** before and **27.3–28.3 fps** after, so
the honest summary is **3.3–3.4× for a single layer and 5–6× for two layers**, not "8× because 8 fps
became 64".

30 fps is the ceiling here: the fixtures are a 30 fps timeline and a real-time consumer cannot show more
frames than the timeline has, so 27.3–29.1 fps is **91–97 % of real time**.

### Playback, measured through the shipped consumer path

Numbers below are from the delivered build (assembly `AD619E4B…`, section 7):

| Case | fps shown | dropped | starved | lag median / p95 | start-up | convert per frame |
| --- | --- | --- | --- | --- | --- | --- |
| single 1080p → 1280x720 | **29.1** | 4 | 4 | −2.3 / 14.7 ms | 269 ms | 1.48 ms |
| single 1080p → 1920x1080 | **29.1** | 4 | 4 | −2.0 / 15.4 ms | 274 ms | 3.53 ms |
| two-layer 1080p → 854x480 | **28.5** | 6 | 6 | −2.3 / 14.7 ms | 325 ms | 0.79 ms |
| two-layer 1080p → 1280x720 | **28.0** | 8 | 8 | −1.6 / 15.0 ms | 411 ms | 1.65 ms |
| two-layer 1080p → 1920x1080 | **28.3** | 7 | 7 | −0.6 / 16.0 ms | 378 ms | 3.94 ms |
| mixed 1080p + portrait → 720p | **28.5** | 6 | 6 | −2.0 / 15.0 ms | 344 ms | 1.64 ms |

Each run is 4 s of timeline in 3.99 s of clock. The 480p row is the two-layer case because a single
layer at 480p is the same code path at a smaller canvas: the earlier profile measured 8.0 fps for the old
path at 480p against 8.2 at 1080p, so the size was never the variable.

### What the reported frame rate counts

Four counters exist and only one of them is the headline. They are not interchangeable, and the bigger
ones are easier to obtain, so each is named here with the number this mission measured:

| Counter | Meaning | Two-layer 1080p → 1920x1080 |
| --- | --- | --- |
| **decoded** | frames the ffmpeg graph wrote to the pipe during the run | 180 in 5.97 s = **30.1 fps** |
| **delivered** | frames the reader thread pulled into the bounded queue of three | up to 3 ahead of the monitor; the queue is what bounds this, so it is never more than the displayed count plus three |
| **displayed** | frames `WorkspaceForm.OnPlayTick` handed to the monitor and counted | 113 in 3.99 s = **28.3 fps** (headless run); 221 in 8.1 s = **27.3 fps** (in-window run) |
| **dropped** | frames that arrived after their presentation instant and were discarded rather than queued (all of them also counted as `starved` ticks) | 7 of 4 s headless; 13 of 8.1 s in-window |

The headline figure is **displayed**. In `WorkspaceForm.OnPlayTick` a frame counts only when all four of
these happen: `LivePreview` hands over a frame that is not ahead of the clock (`TryTakeFrame`), that
bitmap is pushed to the monitor (`_monitor.SetFrame`), the monitor is invalidated, and `_playedFrames` is
incremented. The figure is `_playedFrames / shownSeconds`, where the clock is the same one the playhead
follows, so it is "pictures the monitor was given per second of timeline". Frames decoded but never
handed over are not counted, and frames rejected as late are not counted either — which is why the
decoded rate (30.1 fps here) is *higher* than the displayed rate and must not be quoted as playback.
The headless path (`--preview-playback`) computes the same number from the same consumer call, which is
why the two agree to a tenth of a frame.

**What the range means.** In-window runs of the same source on this machine measured **27.3 to 28.3 fps**
(table below). That is a description of what was observed, not a floor: a slower machine, a busier
machine, or a longer timeline will produce lower numbers, and 27.3 is the low end of the samples taken
this session rather than a minimum the code guarantees. The ceiling is the timeline's own rate — these
fixtures are 1920x1080 at **30 fps**, and a real-time consumer cannot show more pictures than the
timeline has: the transport timer is 16 ms (a 60 Hz ceiling), the timeline asks for 33.3 ms per frame,
and anything faster would be showing the same frame twice. So the observed range is **91–94 % of the
achievable ceiling** at this size, and what is missing is the occasional late timer tick, counted as
dropped.

**Measurement conditions.** Intel i5-12500H (12 cores / 16 threads), 15.6 GB RAM, RTX 3050 Laptop + Iris
Xe, 1920x1080 at 125 % scaling, Windows 11, unlocked session, no application in front other than the
editor during the GUI runs. Headless samples are 4 s of timeline (3.99 s of clock) per case; the
in-window samples are 7.2–8.1 s of a 6 s fixture played past its duration, timed from the editor's own
transport. CPU and memory were sampled from outside the process at 100 ms intervals
(`reports/mission004a/resources.json`); GPU counters came from the same sampler.

Decoded capacity is a separate measurement: with the playhead driven at 4× real time the graph produces
**58.5–90 fps** across runs on this machine, i.e. **2–3×** what the timeline needs even when the machine
is busy with the rest of the regression run. That is capacity, not playback, and it is reported as its
own table rather than merged into the frame rate.

The ceiling is the timeline's own rate. These fixtures are 1920x1080 at **30 fps**, and a real-time
consumer cannot show more than 30 pictures per second of a 30 fps timeline: the timer is 16 ms (a 60 Hz
ceiling), the timeline asks for 33.3 ms per frame, and anything beyond that would be showing the same


### Capacity (playhead moved at 4× to force the decoder past real time)

| Case | capacity | headroom | read / convert per frame |
| --- | --- | --- | --- |
| single 1080p → 1920x1080 | 67 fps | 2.2× real time | 14.9 / 4.9 ms |
| two-layer 1080p → 1280x720 | 90 fps | 3.0× | 8.9 / 2.6 ms |
| two-layer 1080p → 1920x1080 | 58.5 fps | 2.0× | 17.1 / 5.0 ms |

Capacity moves with machine load more than playback does (an earlier, quieter run measured 90 / 90 / 72
fps for the same three cases). The real-time figures above are the ones with a user in front of them and
are far more stable, because they are bounded by the timeline clock.

### What it costs the machine (external sampler, shipped binary)

`tools/measure-preview-resources.ps1` watches the playback run from outside, so the numbers describe the
executable rather than an instrumented build (`reports/mission004a/resources.json`):

| Measure | two-layer 1080p → 1920x1080, 6 s |
| --- | --- |
| CPU, application process | 24.2 % of one core (median 12.6 %, peak 121 %) |
| CPU, application **plus its ffmpeg decoder** | **220 % of one core** mean (2.2 of 16 logical CPUs), peak 1146 % during start-up |
| GPU engine utilisation | **0 %** (GDI composition; no GPU work is asked for) |
| peak working set | 87.5 MB |
| the same run's own counters | 173 frames in 5.97 s (29.0 fps), 6 dropped, 6 starved, start-up 332 ms, lag median −1.3 ms / p95 15.4 ms |
| managed allocations (profile mode, 12 frames) | 260 MB total, now without an 8.3 MB bitmap per frame |

The GPU reading is the expected one, not a missing measurement: the pipeline composites and scales on
the CPU, so the graphics engine is idle. That is also why "use the GPU" was not the answer to the
8 fps problem — the time was in process start-up and seeking, and the hardware-decode experiments
measured slower than software.

### In the real window

`tests/mission003.ps1`, same fixture, same machine, before and after:

| | frames / time | fps | dropped |
| --- | --- | --- | --- |
| before (`v0.4.0`) | 73 in 8.8 s | 8.3 | not reported at the time |
| after, earlier run | 228 in 8.1 s | 28.1 | 8 (6 starved) |
| after, earlier run | 209 in 7.4 s | 28.3 | 6 (5 starved) |
| after, earlier run | 200 in 7.2 s | 27.8 | 9 (4 starved) |
| after, earlier run | 204 in 7.3 s | 27.8 | 9 (5 starved) |
| **after, the final regression reported below** | **221 in 8.1 s** | **27.3** | **13 (5 starved)** |

The spread is **27.3–28.3 fps** across runs of the same source, which is the timer-tick jitter described
above, not a change in the code: the whole point of counting displayed frames is that the number moves
with the machine. The mission reports that range rather than a single number, and does not treat 27.3 as
a guaranteed minimum — it is the lowest sample of this session. The dropped count moves with it (13 of
221 against 9 of 204), because a dropped frame is exactly what a late timer tick produces.

### Pictures from the real window

`tools/workspace-visual/mission004a-shots.ps1` launches the shipped executable on the two-layer 1080p
fixture, checks that the handle it was given belongs to the process it launched, raises that handle, and
refuses to capture unless the window under the centre of its own rectangle belongs to that pid. It then
plays the timeline with a synthesized click on **Play** and reads the transport back through UI
Automation.

| Capture | Image | What it shows |
| --- | --- | --- |
| `docs/mission004a/m4-01-paused-1920x1020.png` | 1920x1080 | the workspace filling the 1920x1020 work area, paused on frame 0 |
| `docs/mission004a/m4-02-playing-1920x1020-a.png` | 1920x1080 | **playing** at 00:00:03:12, monitor overlay `layer 1 \| +1 below` |
| `docs/mission004a/m4-03-playing-1920x1020-b.png` | 1920x1080 | **playing** at 00:00:05:29, the mandelbrot layer advanced |
| `docs/mission004a/m4-04-monitor-crop.png` | 730x420 crop | the program monitor band on its own |
| `docs/mission004a/m4-05-small-1500x925.png` | 1920x1080 | the editor at the smallest window this UI accepts (1500x925) |
| `docs/mission004a/m4-06-end-of-sequence.png` | 1920x1080 | the parked end state: `paused at 00:06.000`, last frame in the monitor, no error |
| `docs/mission004a/m4-07-playing-navigated.png` | 1920x1080 | still playing after the zoom and seek checks above |
| `docs/mission004a/m4-08-exporting-probe-fix.png` | 1120x760 | the export step the fixed probe now catches: `exporting… 27 %` with **Export...** disabled |

Desktop Duplication captures the whole output, so every full-screen image is 1920x1080 with the window on
top; the "window" column of earlier drafts of this table quoted the window rectangle, which is 1920x1020
(a 1920x1080 screen minus its 60 px taskbar) and is not the size of the file.

The transport read 3.400 s and then 6.000 s in the two playing captures, so the picture was moving
because the clock moved, not because a frame was drawn twice. The overlay names the layer that is
contributing on top (`layer 1`) and the one showing through (`+1 below`), which is the composite the
parity suite scores against the export. All eight were taken from the delivered build in one pass
(`reports/mission004a/shots.log`, pid 10680, hwnd 0x900690, assembly `ad619e4b…` printed by the script),
and the two `m4-06`/`m4-07` frames come from `mission004a-gui-checks.ps1`, which records the same pid and
hash in `reports/mission004a/gui-checks.json`.

**The smallest window is not 1200x740.** `WorkspaceForm` sets `MinimumSize = (1180, 720)` in logical
units, which is about 1475x900 physical at 125 % scaling; asking the window manager for 1200x740 physical
comes back as **1500x925**. Mission 003 already recorded that request as `1200x740`, which was the size
asked for rather than the size measured — this mission's capture is named after the measurement, and the
limit is stated here rather than supported by a screenshot of a different size.

### Two capture defects fixed while producing that evidence

The full-screen captures in `tests/mission003.ps1`, `tools/workspace-visual/acceptance-c.ps1` and
`tools/workspace-visual/resize.ps1` photograph the desktop, and a full-screen photograph records whatever
is in front. In an earlier run of this mission that was this agent's own window, so four files named
`ws-15-window-*.png` held pictures of the wrong application while the checks that read window geometry and
UI Automation passed. All three scripts now raise the editor and verify, by hit-test, that it owns the
centre of its own rectangle before writing a capture, failing instead of saving a picture of something
else.

Those four files are **not** evidence for this mission, and neither are the other captures the older
suites write: `docs/workspace` and `docs/gui` are the previous checkpoints' history, so this mission's
commit leaves them exactly as `v0.4.0` committed them rather than replacing a Milestone 2/3 screenshot
with a picture taken by a later build. Every picture this mission offers is in `docs/mission004a`, taken
in one pass from the assembly named in section 7, with the pid and window handle recorded beside it.

`tests/gui-verify.ps1` had the same class of bug in a different place: its "window stays responsive while
exporting" check sampled the status through UI Automation, which costs 0.7–6.4 s per walk on that window
because of the log panel. The export it was watching takes 2.1 s, so the sample landed *after* the run
finished and the check failed on a window that had behaved correctly — and the screenshot it saved
showed the finished state. The poll now reads the label's text and the button's enabled bit straight off
their windows (sub-millisecond), the assertion is unchanged, and the capture now shows `exporting… 27 %`
with **Export...** disabled while the ffmpeg progress lines scroll. That capture is kept as
`m4-08-exporting-probe-fix.png` here; `docs/gui/gui-05-exporting.png` stays at its checkpoint version.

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
follows it. `tests/preview-audio.ps1` passes 6/6, measured on this build:

| Check | Result |
| --- | --- |
| A01 mix | 48000 Hz, 2 ch, not silent, 12.233 s, 134 ms to mix, 2,348,878 bytes |
| A02 alignment | preview 3.000–6.005 s vs export 3.000–6.005 s |
| A03 gap | preview −91.0 dB, export −91.0 dB (silence on both) |
| A04 tone level | 880 Hz at 7.5 s: preview −23.7 dB, export −23.7 dB (delta 0 dB) |
| A05 envelope | 342 windows, **best lag 0 windows, 0.02 dB mean deviation**, worst window 0.08 dB |
| A06 mix latency | 102 ms mean, 134 ms max over three timelines |

The audio device is the playback clock, so a late video frame is dropped rather than allowed to slow the
sound (the transport's own report shows this: the pause above recorded 22.4 fps with 7 dropped and 8
starved frames while the audio kept its position).

---

## 6. Limitations, measured

* **Start-up before the first playback frame was 269–411 ms** at these sizes in the acceptance runs, and
  it grows with how far into the segment playback starts, because the exact-range fix decodes the frames
  before the playhead: on the two-layer 1080p fixture, starting at 0 s / 2 s / 4 s measured **441 / 671 /
  668 ms** (`reports/mission004a/startup-{0,2,4}.json`). A seek during playback shows the still frame
  immediately (the compositor path), so the picture does not freeze on nothing while that start-up
  happens.
* **Seek latency in the application**: still frame median **569 ms** / p95 612 ms, playback restart
  median **558 ms** / p95 649 ms on two-layer 1080p, over eight random positions (this includes the
  application's own start-up and project load, because each sample is a one-shot command). Inside the
  running window a ruler click on the same fixture parks the playhead in **19 ms** and a click during
  playback lands in **475 ms** (section 7), which is the number a user experiences.
* **1080p leaves 2.0–3.0× headroom, not 4×.** A 4K canvas would not be real-time on this machine with this
  architecture: the measured ceiling was 58.5–72 fps at 1920x1080 with two layers of 1080p source,
depending on machine load.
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

`tests/regression.ps1` built once and ran every suite against that build. The assembly hash was recorded
before and after and did not change, so all twelve ran against the same code:

* assembly `src/ReaVideoTrim/bin/Release/net10.0-windows/ReaVideoTrim.dll`
* **SHA-256 `AD619E4B0ED889DFA19180D579DDB11716C6E6E2D3A8704152660D3B323D9236`**, built 2026-10-28 21:17:31
* source revision `62fee38`, **`src` clean** (`source_dirty: false` in the report): the binary is what the
  tree builds, not what a dirty tree happened to contain

An earlier run of the same suites was made from the same source before it was committed and reported
`F399FEBB…49AA` at revision `01c8feb` with `src` dirty. The two binaries differ only in the commit hash
the SDK embeds in `AssemblyInformationalVersion` (`0.1.0+62fee388…` vs `0.1.0+01c8feb…`): rebuilding
the committed tree twice, incrementally and from an empty `obj`, produces `AD619E4B0ED889…` both times.

Final validation run `reg-20261028-225327-e02c51` (23:04:25, assembly `AD619E4B…`, revision `62fee38`,
`src` clean, hash unchanged before and after). **10 of 12 suites passed; 2 failed, both in the automation
layer, not in the editor**:

| suite | result | time | layer |
| --- | --- | --- | --- |
| timeline-core | PASS (235 checks) | 3.6 s | editor |
| validate | PASS | 33.7 s | editor |
| sequence | PASS | 76.6 s | editor |
| preview-parity | PASS (25 checks, incl. 12 playback-path) | 149.9 s | editor |
| preview-audio | PASS (6 checks) | 39.7 s | editor |
| **preview-performance** | **PASS (13 checks)** | 66.9 s | editor |
| preview-verify | PASS | 20.1 s | editor |
| gui-verify | PASS (17 steps) | 43.1 s | editor (GUI) |
| failure-recovery | PASS | 39.4 s | editor |
| mission003 | PASS (9 checks) | 86.4 s | editor (GUI) |
| **desktop-health** | **FAIL (7 of 8 checks)** | 7.2 s | tooling |
| **milestone-c** | **FAIL (2 of 5 editor steps)** | 89.4 s | editor (GUI), blocked by tooling |

The two failures, in full:

* `desktop-health`: check 4, cursor movement. `tool readback 581,403, script readback 445,405` — the
  pointer moved 136 px between two reads of the same request. This is the anomaly above: unexplained,
  not reproduced in isolation, and not something a tolerance is allowed to paper over.
* `milestone-c`: phase A failed with `UI Automation could not read the workspace window (no top-level
  UIA window named like 'REA Video Trim …')`, and phase C then hit `ElementNotAvailableException`, so
  phases B and C reported the missing prerequisite rather than a product assertion. The same suite ran
  green twice on this same binary — `m3c-20261028-223101-3be604` (editor 5 of 5, desktop PASS,
  `release_ready: true`) and inside the previous full run — with the same code and a different desktop
  session state, which is what puts this in the automation layer rather than in the editor.

So the honest sentence is: **every product-level assertion in this build passed; the release was not
validated entirely green, because two automation-layer suites failed on a desktop where synthetic input
and UI Automation intermittently do not land.** The mission's acceptance gates (composited preview,
preview/export parity, synchronised audio, timeline navigation, responsiveness, no export or timeline
regression) are all met by the passing suites above, and the `mission003` GUI run in this same pass
measured playback at **225 frames in 8.2 s (27.4 fps)**.

These runs do write into `docs/gui` and `docs/workspace`, because those older suites keep their captures
next to their code. The commit for this mission restores both directories to the versions
`v0.4.0-mission003-preview-fidelity` committed, so previous checkpoints' screenshots are not silently
replaced by pictures from a later build; the fixed export capture and this mission's own shots live in
`docs/mission004a` instead. `git status` after the commit is the check that the restore held.

### One run id per artefact, and one manifest that ties them together

Earlier in this mission a log filename and a report timestamp were a second apart and it took a minute of
argument to establish whether they described the same run. Four scripts produce this mission's evidence,
so each now records its own identity: a unique `run_id`, its start and finish times, and the assembly
hash it ran against.

| Report | `run_id` | Records |
| --- | --- | --- |
| `reports/regression.json` | `reg-…` | commit, branch, `src` clean flag, every suite with its log filename, plus the screenshots written during the run |
| `reports/mission004a/performance.json` | `m4perf-…` | assembly hash, every check's measured value |
| `reports/mission004a/gui-checks.json` | `m4gui-…` | pid, window handle, assembly hash, the captures it wrote with their SHA-256 |
| `reports/mission004a/shots.json` | `m4shots-…` | pid, handle, class, dpi, assembly hash, every capture with size and SHA-256 |

`tools/mission004a-manifest.ps1` reads all of them, fails when any names a different DLL than the one on
disk, and writes `reports/mission004a/manifest.json`: the commit, the source revision, the DLL and exe
hashes, each run's id and timestamps, the suite list with log paths, the screenshot list, and three
separate verdicts — editor correctness, desktop-control reliability, and overall release readiness. One
file now answers "which build produced this picture", and it is checked rather than asserted: the tool
exits non-zero on a mismatch.

### A regression that was not entirely green

The run `reg-20261028-223446-e69b70` finished 11 of 12 suites, with `failure-recovery` failing, and that
result is preserved as `reports/regression-20261028-223446-failure.json` with its log
`logs/failure-recovery-20261028-224205.log`. The two failing checks were F06 (cancelled export) and F07
(failed export onto a read-only destination), and the assertion that failed in both was `temps == 0`
counted across the whole of `media/out`:

```
[FAIL] F06  Cancel an export part way through
        expected: exit 3, "cancelled", no output file, no temp file, no surviving ffmpeg
        observed: exit=3 in 5.08s; cancelled=True; output=False; temps=1; ffmpeg left=0
```

Every application-level assertion in that line passed. The one temp file was
`.parity-muted.partial-05d6d6bc.mp4` (116,291 bytes, 22:26:53) — a partial export left in the shared
output directory by an interrupted `preview-audio` run, not by the export under test. So the failure was
test isolation, not application behaviour, and the fix (`tests/failure-recovery.ps1`) was **not** in that
build: the suite that ran was the committed version, and the working tree change came afterwards.

The correction scopes the check to temps the run itself creates — a snapshot of the directory is taken
before each export, pre-existing names are recorded and ignored, and newly appeared temps still fail the
check. The suite never deletes anything it did not create. Verified deliberately: with
`.unrelated-stale.partial-deadbeef.mp4` planted in `media/out`, F06 and F07 passed
(`temps left by this run=0 (pre-existing ignored: 2)`) and the planted file was byte-identical afterwards.

### Editor acceptance and desktop control are reported separately

`desktop-health` keeps the strict exact-position assertion and still fails the regression on its own
terms. Milestone C records the health check as an advisory step whose outcome is PASS or WARN — never a
pass when it failed — and its editor verdict comes from its own five steps. A WARN makes
`release_ready: false` in `reports/milestone-c.json` while leaving the editor's result readable, and its
history file (`reports/milestone-c-history.json`) keeps every attempt with its run id so a later pass
cannot erase an earlier failure.

Instrumented cursor movement is exact when nothing else is running (`tools/diagnose-cursor-position.ps1`,
`reports/desktop-control/cursor-diagnostic.json`): Snap To default button is **off**, no other automation
process was present, and three moves (600,400 / 320,700 / 940,240) landed exactly in the tool's own
readback and in a separate process immediately afterwards and 400 ms later. Six consecutive health runs
then gave five exact results and one at **600,399** — 1 px, with the tool's own readback still exact. The
large jump seen once earlier (771,433) is not reproduced under isolation and is not explained by Snap To;
it is classified as environmental interference of unknown source, and neither a tolerance nor a retry was
added. A pointer that moves a pixel while another process is using the desktop is not a property of the
injection path, and hiding it behind a tolerance would have hidden the 171 px case too.

### Interactive checks at the end of the sequence and under playback load

`tools/workspace-visual/mission004a-gui-checks.ps1` drives the real window and measures how long each
action takes to produce its effect (bounded polling, not fixed sleeps):

| # | Check | Observed |
| --- | --- | --- |
| E01 | the window under test is the launched process | pid 30052, hwnd 0x40007E, `WindowsForms10.Window…`, dpi 120 (125 %) |
| E02 | a ruler click near the end seeks there | transport **5.200 s** 19 ms after clicking 5.2 s |
| E03 | play from there starts and advances | `playing (preview audio mixed in 104 ms)` 422 ms after the click, advancing after 92 ms |
| E04 | the run reaches the end and stops itself | `paused at 00:06.000  \|  audio 104 ms`, transport 6.000 s, 3 829 ms after the run started from 5.2 s |
| E05 | the end is not reported as an error | no `outside the sequence` in the status |
| E06 | the monitor still shows a picture at the end | luminance mean 78.7, **std dev 61.2** over 62 752 samples (a blank frame is ~0) |
| E07 | Play at the end replays from the start | transport 0.000 s 4 ms after the click (the status label still read the parked end for that one tick) |
| E08 | Pause during two-layer playback stops the transport | paused 557 ms after the click; transport frozen at 0.800 s over 500 ms (24.8 fps, 5 dropped, 8 starved in that short run) |
| E09 | a ruler click during playback parks the playhead | 1.200 s → **4.500 s** in 475 ms |
| E10 | zoom answers while two layers play | 206 → 288 px/s in 4 ms → 206 in 31 ms, still `playing` |
| E11 | closing takes the decoder and the audio device | 1 decoder while playing, app exited in 5 ms, 0 ffmpeg left |

The same script records the window it drove and the assembly it drove: `reports/mission004a/gui-checks.json`
carries `window: {pid, hwnd}` and `assembly: {exe_sha256, dll_sha256, exe_built}`. The values in the table
are from the run at 21:48 (pid 30052, assembly `ad619e4b…`, 11 of 11 passed).

**Re-run at 23:07 on the same assembly: 8 of 11 passed, and the three failures are click landings, not
editor behaviour.** `reports/mission004a/gui-checks.json` now holds that run (`m4gui-20261028-230744-0b9a23`):
E02 read `transport 0.000 s after clicking 5.2 s` (the ruler click never reached the timeline), E09 read
`1.200 → 3.867 s for a click at 4.500 s` (same cause, and playback therefore kept running), and E10 saw the
zoom change correctly (208 → 291 → 208) but asserted `playing` after the 6 s fixture had run out. The
earlier 11/11 report was overwritten by this re-run, which is exactly the evidence loss run ids are meant
to prevent: the numbers above survive in this document, the JSON for that run does not.

Two behaviours are worth naming because they are design, not defects: a ruler click during playback
stops the run and parks the playhead (the same as Premiere and Resolve), and the app raises its pause
status within about half a second under two-layer load because the click is processed behind the frame
timer. Both are measured above rather than assumed.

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

# what the playback run costs the machine (CPU, decoder included, GPU engines, working set)
powershell -ExecutionPolicy Bypass -File tools\measure-preview-resources.ps1

# the real window, playing, with every capture gated on a foreground check
powershell -ExecutionPolicy Bypass -File tools\workspace-visual\mission004a-shots.ps1

# the end of the sequence, replay, and how fast the UI answers under playback load (11 checks)
powershell -ExecutionPolicy Bypass -File tools\workspace-visual\mission004a-gui-checks.ps1

# one manifest that checks the four reports name the same assembly and lists every artefact
powershell -ExecutionPolicy Bypass -File tools\mission004a-manifest.ps1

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
| `tests/preview-performance.ps1` | new suite (13 checks); records the assembly hash that produced its numbers |
| `tests/preview-parity.ps1` | playback-path parity and frame-alignment checks (12 new) |
| `tests/regression.ps1` | runs the new suite with the others; records the source revision and whether `src` was clean |
| `tools/measure-preview-resources.ps1` | new: CPU (process and process tree), GPU engine and working-set sampler for a playback run |
| `tools/workspace-visual/mission004a-shots.ps1` | new: verified screenshots of the real window while it plays; prints the pid, handle and assembly hash it captured |
| `tools/workspace-visual/mission004a-gui-checks.ps1` | new: 11 interactive checks — end of sequence, replay, pause, seek and zoom latency under load; records the pid, handle and assembly hash with the results |
| `tests/gui-verify.ps1` | busy-state poll reads the controls directly instead of walking UI Automation |
| `tests/mission003.ps1`, `tools/workspace-visual/acceptance-c.ps1`, `tools/workspace-visual/resize.ps1` | refuse to capture a window that is not verified to be in front |
| `src/ReaVideoTrim/Ui/WorkspaceForm.cs` | `MonitorAtUs()`: the last frame is shown at the sequence end, and the decoder is not restarted there |
