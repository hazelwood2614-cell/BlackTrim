# Mission 003 — preview accuracy, timeline navigation and audio

Mission 003 makes the program monitor show what the export will produce, makes the timeline navigable
at high zoom, and gives preview playback synchronized audio. It changes no effects and no transitions.

Baseline: commit `2d60395`, tag `v0.3.0-mission002-milestone-c`, branch
`feature/mission003-preview-fidelity` (the branch was cut before any application code changed).

## What was built

**Multitrack compositing in the monitor.** The monitor used to draw only the top visible video layer.
`Rendering/CompositionLayout.cs` is now the single placement table for a frame — the scale and offset
each layer gets inside the canvas — and both the preview and the export ask it the same question, so
the monitor cannot drift from the delivered picture. Every visible layer is composited in track order
onto the canvas; a portrait clip keeps its aspect ratio and its side margins show the track beneath it;
a hidden track contributes nothing; a gap renders black.

**Preview/export parity harness.** `tests/preview-parity.ps1` renders a fixture sequence and compares
the monitor's own frame against the frame decoded from the exported file at the same timeline position,
resolution-normalised, reporting PSNR and SSIM per case (`reports/preview-parity.json`). Thirteen cases
cover a single layer, two overlapping layers, a portrait overlay, letterboxing, a hidden upper track,
gaps, clip-boundary frames either side of a cut, and different source resolutions.

**Timeline navigation.** `TimelineCanvas` gained a horizontal scroll model (`ScrollUs`, `MaxScrollUs`,
`ViewportFraction`, `ScrollFraction`), a real `HScrollBar` under the timeline that both follows and
drives it, Ctrl+wheel zoom anchored on the pointer, plain-wheel horizontal panning (Shift accelerates
it), `ScrollToPlayhead`, and follow-the-playhead scrolling during playback. Hit-testing, dragging,
trimming and snapping all read the scroll offset, so they behave the same at any zoom. The integer
microsecond timeline model is unchanged.

**Synchronized preview audio.** `Rendering/SequenceAudio.cs` mixes the timeline's audio from the same
sequence document the renderer walks, and `Ui/AudioPlayer.cs` plays that mix through winmm `waveOut`.
The device's played-sample count is the playback clock, so the picture follows the sound. The mix is
also written beside the export, which is what makes the parity measurement in `tests/preview-audio.ps1`
possible: preview mix and export audio are compared by envelope cross-correlation (best lag, mean and
worst deviation) and by band levels at named positions.

## Files

```
src/ReaVideoTrim/Rendering/CompositionLayout.cs   shared layer placement (preview and export)
src/ReaVideoTrim/Rendering/SequenceAudio.cs       timeline audio mix from the sequence graph
src/ReaVideoTrim/Ui/AudioPlayer.cs                waveOut playback, device-position clock
src/ReaVideoTrim/Ui/PreviewMonitor.cs             composites every visible layer, sizes the decode
src/ReaVideoTrim/Ui/TimelineCanvas.cs             scroll model, Ctrl+wheel zoom, scroll-to-playhead,
                                                  accessible name for the canvas
src/ReaVideoTrim/Ui/WorkspaceForm.cs              scrollbar wiring, live status detail, playback clock
tests/preview-parity.ps1                          preview-vs-export comparison      (13 checks)
tests/preview-audio.ps1                           mix, mute, gap and sync checks    (6 checks)
tests/mission003.ps1                              the acceptance run below          (9 checks)
tools/probe-responsiveness.ps1                    toolbar-command latency during playback
tools/probe-audio-device.ps1                      does this machine render waveOut audio at all?
```

## Acceptance run

```
powershell -NoProfile -ExecutionPolicy Bypass -File tests\mission003.ps1
```

It builds first, runs the desktop-control health check, then drives the real window with Windows
`SendInput` and UI Automation and reads the results out of captured pixels and out of the
application's own reported state:

1. launch the layered fixture and seek to 7 s by clicking the time ruler,
2. zoom in twice, page the timeline scrollbar right, then drag a clip while scrolled and zoomed,
3. seek to the start, play with audio, pause, and read the frame count, rate and audio note,
4. resize to 1200x740, undo the drag, seek again, and re-check the panels and the composite,
5. click a toolbar command during playback and time how long the application takes to answer,
6. sample memory and CPU, then close the window through the window manager.

Latest run: **9 of 9 steps, 9 checks, 0 failures** (`reports/mission003.json`, stamp
`20261027-201521`), against the build recorded in `reports/regression.json` (assembly SHA-256
`7BE7B6B1…`, the same build every suite in the regression table below ran against).

| check | observed |
| --- | --- |
| M301 the portrait overlay shows the lower track in its side margins | row 186: 94 blue / 89 green samples (`other,blue,green,blue,other`) |
| M302 the zoom-in control increases the timeline scale | 104 → 203 px/s |
| M303 the scrollbar moves the view along the sequence | view 3.44–9.80 s → 5.88–12.24 s |
| M304 a clip can be dragged while scrolled and zoomed | undo depth 0 → 1 |
| M305 playback reports frames and audio | `paused at 00:08.583 \| 73 frames in 8.8 s (8.3 fps) \| frame 108 ms \| audio 111 ms` |
| M306 every panel survives the smallest window | all present at 1200x740 |
| M307 the composite still renders in the small window | row 139: 89 blue / 64 green samples |
| M308 a toolbar command is handled during playback | zoom 203 → 285 px/s, label changed 376 ms after the click (injection 369 ms) |
| M309 the workspace holds a sane working set | 118.6 MB, idle CPU 0.0 % |

### Evidence

| file | shows |
| --- | --- |
| `docs/workspace/m3-01-composite.png` | the monitor at 7 s: green portrait over the blue clip |
| `docs/workspace/m3-02-scrolled.png` | zoomed and paged: the ruler starts at 00:06.000 |
| `docs/workspace/m3-03-drag-scrolled.png` | the clip moved while the view was scrolled |
| `docs/workspace/m3-04-playing.png` | playback with the transport running |
| `docs/workspace/m3-05-small.png` | the composite at 1200x740 |
| `reports/preview-parity.json` | per-case PSNR/SSIM against decoded export frames |
| `reports/preview-audio.json` | band levels, mute, gap and envelope-lag measurements |
| `reports/preview-benchmark.json` | preview frame time at canvas size and at drawn size |
| `reports/mission003.json` | the acceptance run above |

## Bugs found and fixed while building this

These were all found by measurement, not by reading the code, and each one has a test that fails
without the fix.

**The status line described a view that no longer existed.** The zoom, view range and frame time were
written only from `UpdateTimecode`, which runs when the playhead moves. Zooming or scrolling left the
status bar reporting the previous zoom and a view range that never changed — which is also why the
scrollbar check could not tell whether the scrollbar worked. `ViewChanged` now refreshes the zoom label
and the status detail.

**The UI thread waited on the audio lock 30 times a second.** `AudioPlayer.PositionUs` took a lock and
queried the device; the feeder thread held that lock while it polled the device every 5 ms (and slept
*inside* the lock). A UI-thread trace showed `PlaybackTick` averaging **125 ms** (worst 552 ms), almost
all of it waiting for that lock, so the message loop was busy for most of playback and a toolbar
command could take up to 3.4 s to be handled. The feeder now publishes the device position outside the
lock, `PositionUs` reads it without locking (at most one 5 ms poll stale, far under a frame), and the
feeder sleeps outside the lock. After the change the same trace shows `PlaybackTick` at **0.3 ms**, the
position read at 0.003 ms, playback at **10.5 fps instead of 3.3–4.5**, and a toolbar command answered
in 257–315 ms across repeated runs (of which ~260 ms is the injected click itself).

**The playhead froze because the device position was never asked for.** `MMTIME.wType` is an *input*
field: the caller must say which unit it wants. It was left at zero, every `waveOutGetPosition` call
came back as "not TIME_SAMPLES" and was reported as a position of zero, so the playhead — which follows
that position — stayed at 00:00:00:03 for the whole of playback while the status still said *playing*.
The Milestone C acceptance run's phase B caught this ("playback did not advance the transport"); the
transport now advances in real time and reaches the end of a 12.236 s sequence in about 12 s.

**Every audio buffer was queued unprepared.** The feeder cleared the whole `dwFlags` field before
re-queuing a buffer, which removed `WHDR_PREPARED` along with `WHDR_DONE`, so `waveOutWrite` returned
34 (`WAVERR_UNPREPARED`) for every buffer. Only the `WHDR_DONE` bit is cleared now.

**Failed audio calls were invisible.** Neither `waveOutPrepareHeader` nor `waveOutWrite` had its return
code checked, which is why the two faults above looked like a device that simply would not play. Both
are checked and reported, and `tools/probe-audio-device.ps1` distinguishes a client-side mistake from a
device that accepts buffers and consumes nothing.

**A stalled device froze the picture.** If the device stops advancing (a virtual output with nothing
behind it does this), the picture no longer stops with it: after a 250 ms grace the timeline clock takes
over and the status says so, with the queue depth and device position.

**Tooling faults that were charged to the application.** `Start-Process -ArgumentList` joins arguments
with spaces without quoting, so a path containing a space (this repository's own folder) was split and
the capture failed; `uiaprobe` selected the window by title, which walks every top-level window
(~6 s per call against ~0.7 s by handle); and re-reading the whole control list as a responsiveness
probe charged ~0.7 s per sample to the application, which is where an apparent "18-second stall" came
from. The module now quotes properly, the suites attach by handle, and `uiaprobe poll` watches a single
control every few milliseconds with an optional ready file, so latency can be measured without the
instrument dominating the number. The acceptance run went from about five minutes to about two.

**A check that watched a running transport could not see it.** The acceptance step looked for a `Pause`
control after measuring a toolbar command, and on three runs it reported "no 'Pause' control" while the
window was visibly playing — `ws-06-playing.png` from the same moment shows the status bar reading
*playing (preview audio mixed in 159 ms)*, the timecode at `00:00:05:25 / 00:00:12:00`, and the transport
button reading *Pause*. The read was the fault, not the application: a UI Automation name search over
this window costs **5.8–6.4 s**, against **0.8–2.0 s** attached by window handle, so a check issued just
after a click can complete after the playback it was watching has ended. The steps now report the
measurement before they touch the transport, state the precondition explicitly ("playback did not
start, so nothing is decoding: '<status>'") instead of discovering it three steps later, and the
Milestone C phases attach by handle. With those changes phase B and the acceptance run pass, with no
change to the application's behaviour.

**The build fingerprint tracked the launcher, not the code.** `tests/regression.ps1` hashed
`ReaVideoTrim.exe` before and after a run to prove every suite used one build. The `.exe` is the
apphost, a launcher whose bytes do not change when the source does — it reported "same build" across
changes to the application, which is the opposite of what the check was for. It hashes
`ReaVideoTrim.dll` now, which is where the code is.

## Measurements

| measurement | value | source |
| --- | --- | --- |
| preview vs export, 13 cases | PSNR 35.5–49.9 dB, SSIM 0.908–0.9989 | `reports/preview-parity.json` |
| compositing one two-layer frame | mean 219 ms, max 330 ms over 11 cases | `reports/preview-parity.json` |
| preview mix of the whole timeline | mean 80.5 ms, max 93.1 ms over 3 timelines | `reports/preview-audio.json` |
| preview audio vs export audio | best lag 0 samples; mean 0.02 dB, worst window 0.08 dB over 342 windows | `reports/preview-audio.json` |
| preview frame time, 1920x1080, 2 layers | mean 98 ms, p95 339 ms (10.2 fps) | `reports/preview-benchmark.json` |
| preview frame time, 768x432, 2 layers | mean 76 ms, p95 107 ms (13.2 fps) | `reports/preview-benchmark.json` |
| playback rate during the acceptance run | 73 frames in 8.8 s (8.3 fps) | `reports/mission003.json` |
| toolbar command during playback | 376 ms after the click, injection 369 ms | `reports/mission003.json` |
| idle working set | 118.6 MB, CPU 0.0 % | `reports/mission003.json` |
| control read by window handle / by name | 0.8–2.0 s / 5.8–6.4 s | measured during this mission (`tools/Test-DesktopControlHealth.ps1`, `probe-responsiveness.ps1`) |
| UI tick before/after the audio-lock fix | 125.4 ms mean / 0.30 ms mean | `tools/probe-responsiveness.ps1` trace |

## Regression report

`tests/regression.ps1` runs every suite in one pass against one recorded build. On this machine a single
command window is not long enough for all eleven (about ten minutes end to end), so it was run twice —
ten suites, then `milestone-c` — with `-Append`, and the merged report records the assembly hash before
and after each invocation: the same `ReaVideoTrim.dll` (`7BE7B6B1…`) for all eleven, with no drift.

| suite | result | duration |
| --- | --- | --- |
| `tests/timeline-core.ps1` (235 checks) | PASS | 3.0 s |
| `tests/validate.ps1` (23 checks) | PASS | 33.6 s |
| `tests/sequence.ps1` (39 checks) | PASS | 74.0 s |
| `tests/preview-parity.ps1` (13 checks) | PASS | 72.1 s |
| `tests/preview-audio.ps1` (6 checks) | PASS | 38.4 s |
| `tools/Test-DesktopControlHealth.ps1` (8 checks) | PASS | 5.6 s |
| `tests/preview-verify.ps1` (11 steps) | PASS | 18.9 s |
| `tests/gui-verify.ps1` (17 steps) | PASS | 38.7 s |
| `tests/failure-recovery.ps1` (9 checks) | PASS | 27.3 s |
| `tests/mission003.ps1` (9 steps, 9 checks) | PASS | 84.4 s |
| `tests/milestone-c.ps1` (7 steps, Milestone C) | PASS | 207.3 s |

`reports/regression.json` holds the machine-readable version (`ok: true`, 11 of 11). Every suite
executes against the freshly built executable and prints the path it used.

`tests/milestone-c.ps1` (Milestone C, kept as a regression) is the suite that caught the frozen
transport: its phase B now passes with the audio clock fixed. Its phases drive the window by absolute
coordinates and stop with "the workspace is not the window under X" if any other window is on top of the
workspace, which is intentional — they refuse to click through a foreign window rather than report a
false result. On this shared desktop that means the GUI suites pass when the window is actually in front
and fail loudly when it is not; `gui-verify` failed exactly that way once during this mission (another
window took the foreground while a file dialog was open) and passed on the next run with nothing changed.

## Known limitations

- **Playback is not real time at 1080p.** The frame rate is measured at 10.5 fps for a two-layer
  1920x1080 composite (frame time 48–112 ms). The transport still advances in real time because the
  audio device is the clock, so playback drops frames rather than slowing down. Decoding is already off
  the UI thread; the cost is the per-frame composition and encode-free scaling, not the message loop.
- **Preview audio is mixed once, not streamed.** The whole timeline is mixed up front (80.5 ms for
  12 s), queued in three 100 ms buffers, and seeking re-anchors the device. Seeking therefore has a
  granularity of about 300 ms and there is no sample-accurate scrubbing audio; audio during a drag is
  not attempted.
- **Sync is measured by signal comparison, not by a loopback.** The preview mix and the export's audio
  are compared by envelope cross-correlation and band levels; a real acoustic loopback was not set up,
  so "in sync" means "identical signal and envelope at lag zero".
- **A stalled audio device degrades to silence with a note.** That path is implemented and reported,
  but was exercised by making the device stall (the `waveOutWrite` fault above), not by a device that
  fails on demand.
- **Screen size coverage.** The workspace layout is verified at 1460x900 and 1200x740. The monitor and
  timeline composite correctly at both; nothing above 1920x1080 was available on this machine.
- **GUI suites need a foreground desktop.** A locked workstation is reported as `BLOCKED`; another
  window over the workspace is reported as a failed hit-test rather than clicked through.
- **A control's transient state cannot be polled cheaply.** UI Automation answers on the application's
  own UI thread, and re-reading this window costs 0.8–2.0 s by handle and 5.8–6.4 s by window name. Any
  check that must catch a state lasting a moment (a button that reads *Pause* only while playing) has to
  attach by handle and must not also spend seconds reading: the suites therefore verify playback from
  persistent evidence — the timecode, the captured screenshot and the status line — and the label read is
  only used where the state is long-lived.
- **The playback clock is traceable, not inspectable from outside.** Setting `REA_AUDIO_TRACE=<file>`
  makes the workspace write one CSV line per playback tick (watch ms, origin, target, device position,
  anchor, published sample count, queued buffers, playing, which clock was followed). It is off unless
  the variable is set, and it is how "the transport runs in real time and ends at the sequence end" was
  confirmed from inside the process rather than argued from screenshots.
