# REA Video Trim — Mission 001 proof of concept

A minimal Windows desktop video editor: **import → preview → trim → export**, implemented
independently. It is not CapCut and shares no code, assets or branding with it; it reproduces one
reviewed workflow and stops there.

Status: builds, runs, and exports a verified frame-accurate trim. The automated validation passes
23 of 23 checks (see `reports/validation.json`). Milestone A of the multitrack work — the timeline
document, editing engine, undo/redo, snapping and `.reatl` persistence — is implemented and covered by
235 further checks (see [docs/milestone-A.md](docs/milestone-A.md)). Milestone B adds sequence
evaluation, a deterministic multi-clip/multi-track render graph, sequence export and a project preview
window, covered by 39 sequence checks and 11 window-driven preview checks (see
[docs/milestone-B.md](docs/milestone-B.md)). Milestone C adds the editing workspace — a media
library, a program monitor, an inspector and an interactive multitrack timeline in one resizable
dark window — verified by driving the real window with Windows input and UI Automation (see
[docs/milestone-c.md](docs/milestone-c.md)). Mission 003 makes the monitor composite every visible
layer through the export's own placement table, gives preview playback synchronized audio from the
sequence graph, and adds horizontal scrolling and pointer-anchored zoom to the timeline (see
[docs/mission003.md](docs/mission003.md)).

## Requirements

| Tool | Version used here | Notes |
|---|---|---|
| .NET SDK | 10.0.402 | `net10.0-windows`, WinForms. No NuGet packages are referenced. |
| FFmpeg + ffprobe | 9.0.2 | Discovered on `PATH`. Override with `REA_FFMPEG_PATH` / `REA_FFPROBE_PATH`. |

Nothing is downloaded, installed or elevated. The application manifest requests `asInvoker`.

## Build and launch

```cmd
run.cmd
```

or by hand:

```cmd
cd "src\ReaVideoTrim"
dotnet build -c Release
start "" "bin\Release\net10.0-windows\ReaVideoTrim.exe"
```

## Using the window

1. **Import Video...** — pick a file. The panel shows duration, resolution, frame rate, frame count,
   audio and the file's SHA-256.
2. **Preview** — drag anywhere on the timeline strip to seek; the frame at that time is decoded and
   shown. **Play** streams frames from the playhead at the source frame rate (FFmpeg's `-re`
   pacing); **Pause** stops the decoder.
3. **Trim** — drag either end of the highlighted range on the strip, or type exact values into
   *Start (s)* / *End (s)*, or park the playhead and press **Set start = playhead** /
   **Set end = playhead**. **Whole clip** resets the range.
4. **Export...** — choose an output path. The progress bar reflects decoded output time, and the log
   pane shows the FFmpeg command, its progress keys and any errors.

Export always decodes and re-encodes. A stream copy can only cut on keyframes, so it could not honour
an arbitrary start point; see `docs/parity.md` for the measurements behind that decision.

## Editing workspace (Milestone C)

```cmd
run.cmd --workspace samples\milestone-c\acceptance.reatl media\sequence\seqA_1280x720_red.mp4 ^
        media\sequence\seqB_854x480_blue.mp4 media\sequence\seqC_480x640_green.mp4
```

or, by hand:

```cmd
"src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe" --workspace samples\milestone-c\acceptance.reatl
```

`--workspace <project.reatl>` opens the project (or creates the document at that path if it does not
exist yet) and imports every file listed after it. **Editing workspace...** in the older window opens
the same workspace on a new project.

The window has four regions: a media library on the left, the program monitor in the middle, the
inspector on the right, and the multitrack timeline underneath — all with draggable splitters.

* **Media library** — select an asset for its poster and metadata, **Add to timeline** places it at the
  playhead on the selected track. Double-clicking a row does the same.
* **Timeline** — drag a clip to move it, drag within 7 px of either end to trim it; snap to clip edges,
  ends and the playhead (hold Alt to defeat snapping); Ctrl+wheel zooms, wheel scrolls, **Fit** fits.
  The view follows the sequence until you zoom or scroll by hand.
* **Transport** — Space plays and pauses, Home/End jump to the ends, the arrow keys step one frame at
  the project's rational frame rate, and the timecode reads `HH:MM:SS:FF / total`.
* **Inspector** — exact start, in-point and length in seconds, plus per-track mute and hide switches
  (mute affects the export's audio; hide affects the export's picture).
* **Toolbar** — new / open / save (Ctrl+S), import (Ctrl+I), undo / redo (Ctrl+Z / Ctrl+Y), split at the
  playhead (S), delete (Del) and **Export...** for the complete sequence.

The timeline engine is untouched by this: the workspace calls `TimelineEditor` for every edit,
`SequenceEvaluator` for the monitor and `SequenceExporter` for export.

## Preview fidelity, navigation and audio (Mission 003)

* **The monitor composites every visible layer.** Placement comes from `Rendering/CompositionLayout.cs`,
  the same table the export uses, so a portrait overlay keeps its aspect ratio and the track below
  shows through its side margins, a hidden track contributes nothing, and a gap is black. Verified by
  comparing the monitor's own compositing path against frames decoded from the exported MP4 at the
  same timeline position (13 cases, PSNR 35.5–49.9 dB, SSIM 0.908–0.9989).
* **Preview playback has sound.** `Rendering/SequenceAudio.cs` mixes the timeline's audio from the
  sequence document and `Ui/AudioPlayer.cs` plays it through winmm `waveOut`; the device's played-sample
  count is the playback clock, so the picture follows the sound. The transport falls back to the
  timeline clock with a note in the status bar if the device stalls.
* **The timeline scrolls.** A horizontal scrollbar under the timeline follows and drives the view,
  Ctrl+wheel zooms around the pointer, the wheel pans (Shift pans faster), and playback keeps the
  playhead in view. Hit-testing, dragging, trimming and snapping read the same scroll offset, so they
  behave the same at every zoom. The microsecond timeline model is unchanged.

## Real-time preview (Mission 004A)

* **Playback runs the export's own graph, once.** A playback run is one ffmpeg process decoding the
  same segments, placements and overlay order the export uses, written as raw BGRA and read in order.
  Measured before the change: 177 ms per frame (8 fps) for a single 1080p layer, of which 93 ms was
  starting ffmpeg and seeking — not compositing (7 ms) and not the preview size (480p cost the same as
  1080p). After: **27.3–28.3 fps in the real window** (91–94 % of the 30 fps the timeline can show;
  decode capacity is 58.5–90 fps depending on machine load), with the playback frame pixel-identical to
  the still composite and 35.56 dB against the encoded export, the same as before.
* **Frames are delivered, not requested per layer.** `Rendering/LivePreview.cs` keeps a bounded queue of
  three frames over recycled buffers and hands over the newest frame that is not ahead of the clock;
  late frames are dropped rather than queued, so a slow moment costs picture quality, not audio sync.
* **Scrubbing still uses the still-frame compositor**, which is the responsive path for a drag, and is
  the fallback whenever the graph cannot be started.
* **Hardware decoding is not used**, because it measured slower here (cuda 365 ms, d3d11va 498 ms,
  dxva2 539 ms against software 173 ms per grab with identical pixels). Software is the default and the
  fallback; `--preview-profile` keeps the comparison available.
* **It costs about 2.7 cores of a 16-core machine** to play two 1080p layers to 1920x1080 (application
  plus its ffmpeg decoder, measured from outside the process), with the graphics engine idle at 0 % and
  a 90 MB working set. `tools\measure-preview-resources.ps1` takes that measurement; screenshots of the
  real window playing are in [docs/mission004a](docs/mission004a).

`tools\make-perf-fixtures.ps1` generates the 1080p fixtures used for these measurements
(`media/perf`, gitignored) and the projects in `samples\mission4`. The full write-up, including the
before/after tables, the parity bug this work found and the remaining limitations, is in
[docs/mission004a.md](docs/mission004a.md). The checkpoint is
`v0.4.1-mission004a-real-time-preview`: twelve regression suites pass against that build, and every
number and screenshot in that document names the assembly it came from.

## Multitrack projects

```cmd
run.cmd --preview-project samples\milestone-B-sequence.reatl
```

or, by hand:

```cmd
"src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe" --preview-project samples\milestone-B-sequence.reatl
```

**Open project…** loads any `.reatl`; the seek bar scrubs, **Play**/**Pause** run the sequence at the
project's frame rate, and the header shows the proxy size and the timecode. The preview renders the
project once into a 960-wide proxy using the export's own graph, so what it shows is what an export
produces; the delay before playback is reported as `preparing preview…`. Preview playback is silent
in this milestone.

## Non-interactive modes

The window's own probe, frame-decode and export code is also reachable from a shell. Useful for
automation and for reproducing the validation by hand:

```cmd
set EXE=src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe

%EXE% --probe media\test_20s.mp4 --report reports\probe.json
%EXE% --grab  media\test_20s.mp4 --at 5.0 --out reports\frames\grab-5.000.png
%EXE% --playback media\test_20s.mp4 --at 5.0 --frames 30 --outdir reports\playback
%EXE% --export media\test_20s.mp4 --start 5 --end 12 --out media\out\trim_5-12.mp4 ^
       --log logs\export-5-12.ffmpeg.log --report reports\export-5-12.json

rem timeline projects (Milestone A)
%EXE% --project-sample samples\milestone-A.reatl --asset media\test_20s.mp4
%EXE% --project-info     samples\milestone-A.reatl --report reports\project-info.json
%EXE% --project-validate samples\milestone-A.reatl
%EXE% --selftest --report reports\timeline-core.json
%EXE% --benchmark --report reports\milestone-b-benchmark.json

rem sequences (Milestone B)
%EXE% --sequence-demo   samples\milestone-B-sequence.reatl --media-dir media\sequence
%EXE% --sequence-info   samples\milestone-B-sequence.reatl --report reports\sequence-info.json
%EXE% --sequence-eval   samples\milestone-B-sequence.reatl --at 3.0
%EXE% --sequence-frame  samples\milestone-B-sequence.reatl --at 3.0 --out reports\frames\seq-3.000.png
%EXE% --sequence-export samples\milestone-B-sequence.reatl --out media\out\sequence.mp4 ^
       --log logs\sequence.ffmpeg.log --report reports\sequence-export.json
%EXE% --sequence-proxy  samples\milestone-B-sequence.reatl --out media\out\proxy.mp4 --width 640

rem workspace preview, profiling and playback measurement (Missions 003-004A)
%EXE% --preview-frame     samples\milestone3\layered.reatl --at-us 7000000 --out reports\frames\preview.png
%EXE% --preview-live-frame samples\milestone3\layered.reatl --at-us 7000000 --out reports\frames\live.png
%EXE% --preview-audio     samples\milestone3\layered.reatl --out media\out\preview.wav
%EXE% --preview-benchmark samples\mission4\perf-single-1080p.reatl --frames 6
%EXE% --preview-profile   samples\mission4\perf-single-1080p.reatl --frames 12 --report reports\profile.json
%EXE% --preview-playback  samples\mission4\perf-two-layer-1080p.reatl --seconds 4 --size 1920x1080
%EXE% --preview-plan      samples\mission4\perf-two-layer-1080p.reatl --size 1280x720
```

Exit codes: `0` success, `2` usage error, `3` failure.

## Automated validation

```cmd
tests\validate.cmd
```

The harness checks the source clip, drives the application's import/seek/playback/export paths,
then verifies the result with `ffprobe` and with independent FFmpeg decodes:

- duration and frame count of the export (7.000 s, 210 frames),
- resolution, codec and audio stream,
- a full decode of every output frame with no errors,
- audio signal present (mean volume, not silence),
- **frame content at both cut points**, compared by PSNR against the source frames the counters
  name (FRAME 150 at 5.000 s, FRAME 359 at 11.967 s),
- proof the cut did not snap to a keyframe (comparison against the 4.000 s frame).

Outputs: `reports/validation.json` (machine readable), `logs/validate-<timestamp>.log`
(human readable), `reports/frames/`, `reports/reference/`.

```cmd
powershell -ExecutionPolicy Bypass -File tests\timeline-core.ps1
```

Builds the app and runs the Milestone A suite (235 checks over the compiled classes: document
invariants, every editing operation, undo/redo exactness, snapping in pixels, atomic save and
corrupt/unsupported loads, plus a 300-operation randomized sequence). Outputs
`reports/timeline-core.json` and `logs/timeline-core-<timestamp>.log`.

```cmd
powershell -ExecutionPolicy Bypass -File tests\sequence.ps1
powershell -ExecutionPolicy Bypass -File tests\preview-verify.ps1
```

The Milestone B sequence suite generates its own media, builds the multitrack fixture, renders it
twice and then measures the decoded result — PSNR against named source frames, pixel samples for the
overlap/letterbox/gap cases, and band-limited audio levels with a positive control (`39` checks,
`reports\sequence.json`). The preview suite opens the fixture in the real window, drags the seek bar,
plays and pauses, and reads the picture back from window captures (`11` steps, `reports\preview.json`).

```cmd
tests\milestone-c.cmd
```

(equivalently `powershell -ExecutionPolicy Bypass -File tests\milestone-c.ps1`)

The Milestone C acceptance run builds first, runs the desktop-control health check, then drives the
real window through the whole workflow with Windows `SendInput` and UI Automation: import three files
through the actual file dialog, place clips on two tracks, reload the project, play it, move and trim
clips with drags, split, undo, redo, save, export through the Save dialog, seek across the sequence,
resize the window, and finally verify the exported media with `ffprobe` plus a whole-file decode.
It writes `reports/milestone-c.json`, `logs/milestone-c-<timestamp>.log` and the screenshots in
`docs/workspace/`. The last run passed all 7 steps with no failures; the full-resolution captures
stay in `reports/milestone-c/full/` (not committed) and the downscaled review copies in
`docs/workspace/` are committed.

```cmd
powershell -ExecutionPolicy Bypass -File tests\preview-parity.ps1
powershell -ExecutionPolicy Bypass -File tests\preview-audio.ps1
powershell -ExecutionPolicy Bypass -File tests\preview-performance.ps1
powershell -ExecutionPolicy Bypass -File tests\mission003.ps1
```

Mission 003 adds the preview-fidelity suites. `preview-parity.ps1` renders the parity fixtures and
compares the monitor's own compositing path against frames decoded from the exported MP4 at the same
timeline position — resolution-normalised, PSNR and SSIM per case, thirteen cases covering a single
layer, two overlapping layers, a portrait overlay with transparent side margins, letterboxing, a
hidden upper track, a real gap, the frames either side of two cuts, and different source resolutions
(`reports\preview-parity.json`). `preview-audio.ps1` renders the preview mix with the application's
own mixer and compares it against the export's audio: format and duration, a silent gap at the same
time in both, a muted track, band levels at named positions, and a 100 ms RMS envelope whose best lag
must be zero (`reports\preview-audio.json`).

Mission 004A adds `preview-performance.ps1`, which holds the preview to the real-time target: six
playback runs across the 1080p fixtures at three preview sizes read frames per second, dropped frames,
starvation and the lag between the clock and the picture; three capacity runs move the playhead at 4x,
the only way to ask a correct real-time consumer for more than the timeline rate; three runs time the
still-frame compositor that playback replaced, for the before/after comparison; and eight random
positions measure seek latency inside the application (`reports\mission004a\performance.json`).
`preview-parity.ps1` now also compares frames decoded by the playback path against the export, and
checks that the same frame index scores highest against its neighbours on moving footage.

`tests\mission003.ps1` is the Mission 003 acceptance run, driven through the real window: launch the
layered fixture, check the composite by captured pixels, zoom, page the timeline scrollbar, drag a
clip while scrolled, play with audio, resize to 1200x740 and re-check the layout, time a toolbar
command while frames decode, sample memory and CPU, and close the window through the window manager
(`reports\mission003.json`, screenshots in `docs\workspace\m3-*.png`).

```cmd
powershell -ExecutionPolicy Bypass -File tests\regression.ps1
```

Runs every suite above in one pass against one recorded build: it builds once, keeps each suite's own
report and log, continues past a failing suite, and exits non-zero if any failed. The build is
fingerprinted by the SHA256 of `ReaVideoTrim.dll` — the assembly the code lives in, not the apphost
launcher, whose bytes do not change when the source does — before and after each invocation, so "every
suite ran against the same build" is checked rather than asserted. Outputs `reports\regression.json` and
`logs\regression-<timestamp>.log`; the per-suite console output lands in `logs\<suite>-<timestamp>.log`.

All eleven suites take about ten minutes, longer than one command window, so `-Only a,b,c` runs a subset
and `-Append` merges the result into the report an earlier invocation wrote. The report keeps every
invocation's hash pair, so a merged report still shows whether the suites shared one build.

All suites run against the freshly built executable and print the path they used; `tests\validate.ps1`,
`tests\timeline-core.ps1`, `tests\milestone-c.ps1` and `tests\mission003.ps1` build first, and
`tests\regression.ps1` builds once for all of them (its suites are then run with `-SkipBuild` where
that is supported).

## Layout

```
src/ReaVideoTrim/     application source (WinForms, C#)
  Program.cs          entry point, GUI/CLI dispatch
  MainForm.cs         window: import, preview, trim, export, log
  TimelineStrip.cs    timeline + range selector control
  MediaProbe.cs       ffprobe-backed import/metadata
  FrameSource.cs      preview decode (single frame and continuous)
  TrimExporter.cs     frame-accurate export, progress, cancel
  CommandLine.cs      non-interactive modes (same code paths)
  FfmpegLocator.cs    ffmpeg/ffprobe discovery
  Timeline/           Milestone A engine (no UI):
    ProjectModels.cs    document entities + invariants
    TimelineEditor.cs   add/move/trim/split/delete/track operations
    EditHistory.cs      undo/redo + TimelineSession
    SnapEngine.cs       snap candidates and tie-breaking
    TimelineMath.cs     microseconds <-> pixels, zoom, timecode
    ProjectStore.cs     .reatl load/save, atomic write
    ProjectSample.cs    sample project + --project-info view
    SequenceEvaluator.cs composition at an instant, segments, frame maths
    SequenceDemo.cs     the multitrack fixture + sequence JSON views
    TimelineBenchmark.cs 1k/10k-clip benchmark
    TimelineSelfTest.cs the 235-check suite
  Rendering/          Milestone B renderer (no UI):
    RenderPlan.cs       project -> one deterministic ffmpeg command
    SequenceExporter.cs transactional render, read-back validation
    SequencePreview.cs  preview proxy + frame access
    SequencePlayer.cs   wall-clock paced playback queue
    CompositionLayout.cs shared layer placement, used by preview and export alike (Mission 003)
    SequenceAudio.cs    timeline audio mix derived from the sequence graph (Mission 003)
  ProjectPreviewForm.cs project preview window
  Ui/                 Milestone C workspace (WinForms only, no editing rules):
    UiTheme.cs          palette, fonts, flat buttons
    WorkspaceForm.cs    the workspace window and its commands
    TimelineCanvas.cs   ruler, tracks, clips, trim handles, snap, zoom, playhead
    PreviewMonitor.cs   the program monitor
    TimelinePreview.cs  frame decode for the monitor
    AudioPlayer.cs      winmm waveOut playback; the device position is the playback clock
    MiniToggle.cs       the inspector's track switches
media/                generated test clip and exported results
samples/              example .reatl projects
samples/demo/         verified Milestone B and C exports (demonstration videos)
samples/milestone-c/  the Milestone C acceptance project
tests/validate.ps1    automated end-to-end validation
tests/timeline-core.ps1  Milestone A suite runner
tests/sequence.ps1    Milestone B sequence suite (generates its own media)
tests/preview-verify.ps1  window-driven preview verification
tests/preview-parity.ps1  preview vs decoded export frames (PSNR/SSIM per case)
tests/preview-audio.ps1  preview mix vs export audio, envelope lag, mute and gaps
tests/milestone-c.ps1   Milestone C acceptance run (drives the real window)
tests/mission003.ps1    Mission 003 acceptance run (drives the real window)
tests/regression.ps1    every suite in one pass against one recorded build
tools/                desktop-control toolchain used by the acceptance run:
  DesktopTools.psm1     capture / input / UI Automation interface
  WindowsDesktopControl the physical-pixel input + Desktop Duplication capture tool (C#)
  uia-probe/            the UI Automation probe (C#)
  TestApp/              the disposable target for the health check
  Test-DesktopControlHealth.ps1  eight-check, non-destructive self-test
  probe-responsiveness.ps1       toolbar-command latency while frames decode
  probe-audio-device.ps1         does this machine render waveOut audio at all?
  TOOLS.md              how to call the tools and read their results
  workspace-visual/     the acceptance phases
reports/              validation JSON, extracted frames, reference frames
logs/                 FFmpeg and validation logs
analysis/             read-only CapCut evidence + REA evidence
docs/                 environment report, investigation, parity, baseline, milestones
```

## Documentation

- [docs/environment-report.md](docs/environment-report.md) — Phase 1 audit: REA, CapCut, toolchain.
- [docs/capcut-workflow-investigation.md](docs/capcut-workflow-investigation.md) — Phase 2: what was
  observed about the reference workflow, and what was not.
- [docs/rea-investigation-report.md](docs/rea-investigation-report.md) — how REA was used and what it
  did and did not establish.
- [docs/parity.md](docs/parity.md) — feature-by-feature comparison, deviations, confirmed
  limitations, recommended next milestone.
- [docs/baseline.md](docs/baseline.md) — the frozen, verified Mission 001.5 baseline and backup.
- [docs/milestone-A.md](docs/milestone-A.md) — the timeline document format, editing semantics,
  undo design, snapping rules, test results and limitations.
- [docs/milestone-B.md](docs/milestone-B.md) — sequence evaluation, the render graph, compositing and
  audio behaviour, the preview, benchmark numbers, test results and limitations.
- [docs/milestone-c.md](docs/milestone-c.md) — the workspace layout, interaction rules, acceptance
  run, every defect found by looking at the running window, and the remaining limits.
- [docs/desktop-control-feasibility.md](docs/desktop-control-feasibility.md) — the desktop-automation
  audit: what is verified, what is partial, and what was missing at the time of the audit.
- [docs/mission002-design.md](docs/mission002-design.md) — the multitrack design and acceptance tests.

## Cleanup

This application writes nothing outside the project directory except an opt-in file you choose in
the Export dialog. It has no installer, no service, no autostart entry, no registry writes and no
network access. Deleting the project folder removes it completely.
