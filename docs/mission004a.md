# Mission 004A — Real-time preview performance

Baseline: `v0.4.0-mission003-preview-fidelity` (`b3a57da`).
Branch: `feature/mission004a-preview-performance`.

The program monitor played at about **8 fps**. This mission measured where the time actually went,
replaced the part that was measured as the bottleneck, and took playback to **27.8–28.3 fps in the real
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
shipped build (`still_compositing` in `reports/mission004a/performance.json`, 20:20). Both are shown so
the comparison does not rest on one lucky run.

| Case | before, per frame (pre-change profile) | before, per frame (shipped build) | after |
| --- | --- | --- | --- |
| single 1080p, canvas 1920x1080 | 122.2 ms mean / 177.6 ms median = **8.2 / 5.6 fps** | 148.0 ms = **6.8 fps** | **29.1 fps** at 1920x1080 |
| single 1080p, 720p preview | 118.6 ms mean / 175.6 ms median = **8.4 / 5.7 fps** | 116.6 ms = **8.6 fps** | **28.5 fps** at 1280x720 |
| single 1080p, 480p preview | 125.6 ms mean / 177.3 ms median = **8.0 / 5.6 fps** | — | 28.5 fps at 854x480 (two-layer case; the consumer path shows the same rate at every size) |
| two-layer 1080p, canvas | 218.5 ms = **4.6 fps** | 185.9 ms = **5.4 fps** | **28.5 fps** at 1920x1080 |
| two-layer 1080p, 720p / 480p preview | 168.7 ms = **5.9 fps** (display size) | 140.5 ms = **7.1 fps** (display size) | **28.5 fps** at both |
| mixed 1080p + portrait | 196.6 ms = **5.1 fps** | 168.8 ms = **5.9 fps** | **28.5 fps** at 1280x720 |

Two things are worth reading off it. The old path's frame rate barely moved with preview size — 480p and
1080p cost the same 120–125 ms — which is why "decode smaller" could not have worked. And its per-frame
cost is bimodal: a frame it has already composited is nearly free (a bitmap cache hit), a new one pays a
process start, so the mean (8.2 fps) flatters it and the median (5.6 fps) is what a moving picture gets.
The measured rate through the real consumer loop was **8.3 fps** before and **27.8–28.3 fps** after, so
the honest summary is **3.4–3.5× for a single layer and about 5× for two layers**, not "8× because 8 fps
became 64".

30 fps is the ceiling here: the fixtures are a 30 fps timeline and a real-time consumer cannot show more
frames than the timeline has, so 27.8–29.1 fps is **93–97 % of real time**.

### Playback, measured through the shipped consumer path

| Case | fps shown | dropped | starved | lag median / p95 | start-up | convert per frame |
| --- | --- | --- | --- | --- | --- | --- |
| single 1080p → 1280x720 | **28.5** | 6 | 6 | −2.0 / 15.0 ms | 381 ms | 1.83 ms |
| single 1080p → 1920x1080 | **29.1** | 4 | 4 | −2.0 / 15.4 ms | 269 ms | 3.85 ms |
| two-layer 1080p → 854x480 | **28.5** | 6 | 6 | −2.3 / 14.7 ms | 347 ms | 0.93 ms |
| two-layer 1080p → 1280x720 | **28.5** | 6 | 6 | −2.3 / 14.7 ms | 326 ms | 1.77 ms |
| two-layer 1080p → 1920x1080 | **28.5** | 6 | 6 | −1.3 / 15.7 ms | 342 ms | 3.44 ms |
| mixed 1080p + portrait → 720p | **28.5** | 6 | 6 | −2.3 / 14.7 ms | 343 ms | 1.45 ms |

### What the 28 fps actually counts

It is **displayed** frames, not decoded ones, and the distinction matters because the number is easy to
inflate. In `WorkspaceForm.OnPlayTick` a frame counts only when all four of these happen: `LivePreview`
hands over a frame that is not ahead of the clock (`TryTakeFrame`), that bitmap is pushed to the monitor
(`_monitor.SetFrame`), the monitor is invalidated, and the count `_playedFrames` is incremented. The
figure is `_playedFrames / shownSeconds`, where the clock is the same one the playhead follows, so it is
"pictures the monitor was given per second of timeline" — frames decoded but skipped to catch up are not
counted, and frames decoded and then dropped because they were late are not counted either. Both are
reported separately (`dropped`, `starved`). The headless path (`--preview-playback`) computes it the same
way from the same consumer call, which is why the two agree to a tenth of a frame.

Decoded capacity is a different measurement and is reported as such: with the playhead driven at 4× real
time it is **71.5–90 fps**, i.e. the decoder can produce 2.4–3× what the timeline needs.

The ceiling is the timeline's own rate. These fixtures are 1920x1080 at **30 fps**, and a real-time
consumer cannot show more than 30 pictures per second of a 30 fps timeline: the timer is 16 ms (a 60 Hz
ceiling), the timeline asks for 33.3 ms per frame, and anything beyond that would be showing the same
frame twice. 27.8–28.5 fps is therefore **93–95 % of the achievable ceiling**, and what is missing is the
occasional late timer tick, counted as dropped (6 of ~170 frames in the acceptance runs). With no ceiling
applied the same path delivers 71.5–90 fps; that is capacity, not playback.

### Capacity (playhead moved at 4× to force the decoder past real time)

| Case | capacity | headroom | read / convert per frame |
| --- | --- | --- | --- |
| single 1080p → 1920x1080 | 90 fps | 3.0× real time | 10.5 / 3.8 ms |
| two-layer 1080p → 1280x720 | 90 fps | 3.0× | 6.9 / 1.8 ms |
| two-layer 1080p → 1920x1080 | 71.5 fps | 2.4× | 14.0 / 4.5 ms |

### What it costs the machine (external sampler, shipped binary)

`tools/measure-preview-resources.ps1` watches the playback run from outside, so the numbers describe the
executable rather than an instrumented build (`reports/mission004a/resources.json`):

| Measure | two-layer 1080p → 1920x1080, 6 s |
| --- | --- |
| CPU, application process | 79 % of one core (median 76 %, peak 165 %) |
| CPU, application **plus its ffmpeg decoder** | **266 % of one core** mean (2.7 of 16 logical CPUs), peak 987 % during start-up |
| GPU engine utilisation | **0 %** (GDI composition; no GPU work is asked for) |
| peak working set | 89.7 MB |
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
| **after, the regression reported below** | **200 in 7.2 s** | **27.8** | 9 (4 starved) |

The spread is 27.8–28.3 fps across runs of the same build, which is the timer-tick jitter described
above, not a change in the code: the whole point of counting displayed frames is that the number moves
with the machine. The conservative figure — 27.8 fps — is the one quoted for this checkpoint.

### Pictures from the real window

`tools/workspace-visual/mission004a-shots.ps1` launches the shipped executable on the two-layer 1080p
fixture, checks that the handle it was given belongs to the process it launched, raises that handle, and
refuses to capture unless the window under the centre of its own rectangle belongs to that pid. It then
plays the timeline with a synthesized click on **Play** and reads the transport back through UI
Automation.

| Capture | Window | What it shows |
| --- | --- | --- |
| `docs/mission004a/m4-01-paused-1920x1020.png` | 1920x1020 px | the workspace at the full work area, paused on frame 0 |
| `docs/mission004a/m4-02-playing-1920x1020-a.png` | 1920x1020 px | **playing** at 00:00:03:12, monitor overlay `layer 1 \| +1 below` |
| `docs/mission004a/m4-03-playing-1920x1020-b.png` | 1920x1020 px | **playing** at 00:00:05:29, the mandelbrot layer advanced |
| `docs/mission004a/m4-04-monitor-crop.png` | 730x420 crop | the program monitor band on its own |
| `docs/mission004a/m4-05-small-1500x925.png` | 1500x925 px | the smallest window this UI accepts |
| `docs/mission004a/m4-06-end-of-sequence.png` | 1920x1020 px | the parked end state: `paused at 00:06.000`, last frame in the monitor, no error |
| `docs/mission004a/m4-07-playing-navigated.png` | 1920x1020 px | still playing after the zoom and seek checks above |

The transport read 3.400 s and then 6.000 s in the two playing captures, so the picture was moving
because the clock moved, not because a frame was drawn twice. The overlay names the layer that is
contributing on top (`layer 1`) and the one showing through (`+1 below`), which is the composite the
parity suite scores against the export.

**The smallest window is not 1200x740.** `WorkspaceForm` sets `MinimumSize = (1180, 720)` in logical
units, which is about 1475x900 physical at 125 % scaling; asking the window manager for 1200x740 physical
comes back as **1500x925**. Mission 003 already recorded that request as `1200x740`, which was the size
asked for rather than the size measured — this mission's capture is named after the measurement, and the
limit is stated here rather than supported by a screenshot of a different size.

### Two capture defects fixed while producing that evidence

The full-screen captures in `tests/mission003.ps1`, `tools/workspace-visual/acceptance-c.ps1` and
`tools/workspace-visual/resize.ps1` photographed the desktop, and a full-screen photograph records
whatever is in front. In an earlier run of this mission that was this agent's own window, so four files
named `ws-15-window-*.png` held pictures of the wrong application while the checks that read window
geometry and UI Automation passed. Those four files were restored to the versions the previous checkpoint
committed — they are **not** evidence for this mission — and all three scripts now raise the editor and
verify, by hit-test, that it owns the centre of its own rectangle before writing a capture, failing
instead of saving a picture of something else.

`tests/gui-verify.ps1` had the same class of bug in a different place: its "window stays responsive while
exporting" check sampled the status through UI Automation, which costs 0.7–6.4 s per walk on that window
because of the log panel. The export it was watching takes 2.1 s, so the sample landed *after* the run
finished and the check failed on a window that had behaved correctly — and the screenshot it saved as
`gui-05-exporting.png` showed the finished state. The poll now reads the label's text and the button's
enabled bit straight off their windows (sub-millisecond), the assertion is unchanged, and the capture now
shows `exporting… 29 %` with **Export...** disabled while the ffmpeg progress lines scroll.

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
| A01 mix | 48000 Hz, 2 ch, not silent, 12.233 s, 115 ms to mix, 2,348,878 bytes |
| A02 alignment | preview 3.000–6.005 s vs export 3.000–6.005 s |
| A03 gap | preview −91.0 dB, export −91.0 dB (silence on both) |
| A04 tone level | 880 Hz at 7.5 s: preview −23.7 dB, export −23.7 dB (delta 0 dB) |
| A05 envelope | 342 windows, **best lag 0 windows, 0.02 dB mean deviation**, worst window 0.08 dB |
| A06 mix latency | 87 ms mean, 115 ms max over three timelines |

The audio device is the playback clock, so a late video frame is dropped rather than allowed to slow the
sound (the transport's own report shows this: the pause above recorded 22.4 fps with 7 dropped and 8
starved frames while the audio kept its position).

---

## 6. Limitations, measured

* **Start-up before the first playback frame was 256–321 ms** at these sizes in the acceptance runs, and
  it grows with how far into the segment playback starts, because the exact-range fix decodes the frames
  before the playhead: on the two-layer 1080p fixture, starting at 0 s / 2 s / 4 s measured **441 / 671 /
  668 ms** (`reports/mission004a/startup-{0,2,4}.json`). A seek during playback shows the still frame
  immediately (the compositor path), so the picture does not freeze on nothing while that start-up
  happens.
* **Seek latency in the application**: still frame median **514 ms** / p95 600 ms, playback restart
  median **535 ms** / p95 589 ms on two-layer 1080p, over eight random positions (this includes the
  application's own start-up and project load, because each sample is a one-shot command). Inside the
  running window a ruler click on the same fixture parks the playhead in **17 ms** and a click during
  playback lands in **476 ms** (section 4), which is the number a user experiences.
* **1080p leaves 2.4× headroom, not 4×.** A 4K canvas would not be real-time on this machine with this
  architecture: the measured ceiling is 71.5 fps at 1920x1080 with two layers of 1080p source.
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
* **SHA-256 `F399FEBB69BB9289E36661A964C63F6BE733192AC171E57363669C05702149AA`**, built 2026-10-28 20:35:30
* source revision `01c8feb` plus the `WorkspaceForm` change described in section 2 (which is in the
  checkpoint commit this document ships with)

| suite | result | time |
| --- | --- | --- |
| timeline-core | PASS (235 checks) | 3.0 s |
| validate | PASS | 33.6 s |
| sequence | PASS | 73.8 s |
| preview-parity | PASS (25 checks, incl. 12 playback-path) | 140.6 s |
| preview-audio | PASS (6 checks) | 37.6 s |
| **preview-performance** | **PASS (13 checks)** | 64.5 s |
| desktop-health | PASS (6 checks) | 6.4 s |
| preview-verify | PASS | 18.4 s |
| gui-verify | PASS (17 steps) | 36.9 s |
| failure-recovery | PASS | 26.8 s |
| milestone-c | PASS (6 of 6 steps) | 196.8 s |
| mission003 | PASS (9 checks) | 78.1 s |

**12/12 suites passed, 0 failed** (`reports/regression.json`, `ok: true`). The Mission 003 acceptance run
measured playback through the real window in the same pass: **200 frames in 7.2 s (27.8 fps), 9 dropped,
4 starved**.

Running the suites in this order also re-ran the GUI evidence: `docs/gui/gui-05-exporting.png` was
rewritten by the fixed probe and shows `exporting… 29 %`, and the four `ws-15-window-*.png` captures were
rewritten by the guarded scripts, each verified to be the editor before it was saved. The previous
checkpoint's versions of those four files remain in `v0.4.0-mission003-preview-fidelity` for history.

### Interactive checks at the end of the sequence and under playback load

`tools/workspace-visual/mission004a-gui-checks.ps1` drives the real window and measures how long each
action takes to produce its effect (bounded polling, not fixed sleeps):

| # | Check | Observed |
| --- | --- | --- |
| E01 | the window under test is the launched process | pid 37552, `WindowsForms10.Window…`, dpi 120 (125 %) |
| E02 | a ruler click near the end seeks there | transport **5.200 s** 17 ms after clicking 5.2 s |
| E03 | play from there starts and advances | `playing (preview audio mixed in 119 ms)` 417 ms after the click, advancing after 93 ms |
| E04 | the run reaches the end and stops itself | `paused at 00:06.000  \|  audio 119 ms`, transport 6.000 s |
| E05 | the end is not reported as an error | no `outside the sequence` in the status |
| E06 | the monitor still shows a picture at the end | luminance mean 78.7, **std dev 61.2** over 62 752 samples (a blank frame is ~0) |
| E07 | Play at the end replays from the start | transport 0.000 s 5 ms after the click |
| E08 | Pause during two-layer playback stops the transport | paused 546 ms after the click; transport frozen at 0.800 s over 500 ms |
| E09 | a ruler click during playback parks the playhead | 1.167 s → **4.500 s** in 476 ms |
| E10 | zoom answers while two layers play | 206 → 288 px/s in 2 ms → 206 in 3 ms, still `playing` |
| E11 | closing takes the decoder and the audio device | 1 decoder while playing, app exited in 4 ms, 0 ffmpeg left |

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
| `tests/regression.ps1` | runs the new suite with the others; records the source revision and whether `src` was clean |
| `tools/measure-preview-resources.ps1` | new: CPU (process and process tree), GPU engine and working-set sampler for a playback run |
| `tools/workspace-visual/mission004a-shots.ps1` | new: verified screenshots of the real window while it plays |
| `tools/workspace-visual/mission004a-gui-checks.ps1` | new: 11 interactive checks — end of sequence, replay, pause, seek and zoom latency under load |
| `tests/gui-verify.ps1` | busy-state poll reads the controls directly instead of walking UI Automation |
| `tests/mission003.ps1`, `tools/workspace-visual/acceptance-c.ps1`, `tools/workspace-visual/resize.ps1` | refuse to capture a window that is not verified to be in front |
| `src/ReaVideoTrim/Ui/WorkspaceForm.cs` | `MonitorAtUs()`: the last frame is shown at the sequence end, and the decoder is not restarted there |
