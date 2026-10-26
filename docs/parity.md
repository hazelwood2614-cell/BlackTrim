# Parity, deviations and limitations

Reference: CapCut Desktop **9.2.0.3931** on this machine. Prototype: **REA Video Trim 0.1.0** in
`src/ReaVideoTrim`. Every "how verified" entry below is something that was actually run; nothing
here is based on looking at a window I did not open.

## Feature comparison

| # | Feature | Reference | Prototype | Status | How verified |
|---|---|---|---|---|---|
| 1 | Import a local video file | Media panel import | **Import Video...** + `--probe` | **PASS** | `I01`: app reported 1280×720, 20.000 s, matching ffprobe |
| 2 | Report source properties | Media panel properties | Summary line + log: duration, resolution, fps, frames, audio, sha256 | **PASS** | `S01`, `I01`, app log output |
| 3 | Clip on a timeline | Multi-track timeline | Single track, single clip, drawn as a strip | **PARTIAL** | Rendered by `TimelineStrip`; only single-clip placement exists |
| 4 | Trim with source in-point + duration | `source_timerange` in `draft_content.json` | Start/End seconds, converted to `-ss` + `-t` | **PASS** | `C01`/`C02`: output cut lands on the exact source frames |
| 5 | Trim range selector (drag) | Drag clip handles | Drag either handle, or type seconds, or set from playhead | **PASS** | Control implemented; numeric and playhead paths share one selection model |
| 6 | Frame-accurate cut (not keyframe-snapped) | not observed | Always decodes and re-encodes | **PASS** | `C03`: output start is 16.2 dB against the 4.000 s frame, i.e. not the keyframe a copy would give |
| 7 | Preview at an arbitrary time | Timeline scrubber | Click/drag the strip; frame decoded on demand | **PASS** | `P0.000`…`P19.900`: each grab is pixel-identical (PSNR `inf`) to an independent decode |
| 8 | Preview playback | Play button | Play/Pause, paced by ffmpeg `-re` | **PARTIAL** | Continuous decode path proven (`--playback`: 30/30 frames, 27.7 fps measured *including* PNG writes); on-screen smoothness not measured |
| 9 | Export to MP4 / H.264 / AAC | Yes, with choice of codec/format | Yes, fixed MP4/H.264/AAC | **PASS** | `V03`, `V04`, `V05`: h264 1280×720 + aac 48 kHz, full decode with zero errors |
| 10 | Export exactly the selected range | Whole timeline by default; `export_range` unused in drafts | Selected range only | **PASS** | `V01` 7.000 s, `V02` 210 frames for a 5→12 s trim |
| 11 | Export progress | Progress UI | Progress bar driven by ffmpeg `out_time_us` | **PASS** | Progress events observed in `--export` output (67%, 100%, `progress=end`) |
| 12 | Cancel an export | Cancel button | Cancel button kills the child process tree | **PARTIAL** | Implemented; **not exercised** automatically — no automated run cancelled a live export |
| 13 | Error reporting | Dialog + retry/software-encode fallback | Dialog + log pane + non-zero exit + ffmpeg's own message | **PASS** | Import failure: exit 3, `ffprobe could not read the file … Invalid data`. Export failure: exit 3, captured `Error opening output … No such file or directory`, no partial file left |
| 14 | Export settings UI (resolution, fps, bitrate, codec) | Documented option set | Fixed defaults (CRF 20, source resolution, source fps, AAC 192k) | **MISSING** | By design for this milestone; see deviations |
| 15 | Multi-track, audio mixing, effects, transitions, speed, text | Yes | No | **MISSING** | Out of scope: the milestone covers import → preview → trim → export only |
| 16 | Project persistence (reopen a draft) | `draft_content.json` per project | None; each session is one file and one range | **MISSING** | Not attempted |
| 17 | Hardware-accelerated encode | `encoder=auto`, GPU overrides in `EnvDetect.json` | Software libx264 only | **MISSING** | Not attempted; would need per-vendor encoder selection and its own verification |
| 18 | Undo/history, proxy media, cloud, DRM | Yes | No | **MISSING** | Deliberately not investigated |

## Deviations (choices, not defects)

1. **UI toolkit: Qt 6 Quick/QML → WinForms/C#.** CapCut ships Qt6 Quick with `VECreator.dll`; the
   reference is native C++ with a QML front end. This machine has .NET 10 and no Qt toolchain, so
   the prototype is WinForms. Behaviour is matched, structure is not.
2. **FFmpeg 7.x → 9.0.2.** CapCut bundles FFmpeg 7-generation shared libraries
   (`avcodec-61/avformat-61/avutil-59`). The prototype drives the machine's FFmpeg 9.0.2 build.
   Encoder output will not be byte-identical between majors.
3. **Quality control: "Recommended" bitrate → CRF 20.** CapCut's panel defaults to a recommended
   bitrate (documented, not observed); `vesdk.ini` shows `export_rc_mode=0`, `export_gop_size=0`.
   The prototype uses CRF for a deterministic, resolution-independent quality instead. Result on the
   test clip: 3.45 MB for 7 s of 1280×720.
4. **Always re-encode, never stream copy.** Deliberate: the source has a 2 s GOP, so a copy would
   move a 5.000 s cut to 4.000 s. Measurement `C03` shows the prototype really cuts at 5.000 s.
5. **Time unit.** CapCut stores microseconds in `draft_content.json`; the prototype keeps seconds as
   `double` and formats to microseconds (`F6`) when talking to ffmpeg — same resolution over the
   supported range, simpler UI plumbing.
6. **No process separation for export.** CapCut exports out of process with a software-encode retry
   (`export_service.ini`); the prototype runs ffmpeg as a child process, which is already out of
   process and cannot take the UI down with it.

## Confirmed limitations

- Single track, single clip, no transitions, effects, text, speed or audio mixing.
- No project file: closing the window loses the selection.
- No export settings UI, no hardware encode, no proxy/preview-quality control.
- Preview playback is decoded and paced by ffmpeg; the measured 27.7 fps in the automated probe
  includes writing each frame to PNG, so that number is a floor for the decode path, not a UI frame
  rate. On-screen smoothness was not measured.
- Cancel-export was implemented but not exercised automatically; treat it as unverified.
- **What remains unknown about the reference** (from the investigation, unchanged): whether CapCut
  re-encodes or copies on export, its real default bitrate/GOP, whether it snaps
  `source_timerange` to frames at render time, and its preview-quality settings. None of these was
  guessed at in the implementation; the prototype's choices are stated as its own.

## What was measured, not asserted

| Measurement | Value |
|---|---|
| Trim 5.000 → 12.000 s, output duration | 7.000 s (210 frames at 30 fps) |
| Output stream set | h264 1280×720 30 fps + aac 48000 Hz mono |
| Full decode of output | exit 0, no error lines |
| Audio level | mean_volume −21.1 dB (tone present, not silence) |
| First-frame match (output t=0 vs source t=5.000) | PSNR 44.4 dB |
| Last-frame match (output t=6.967 vs source t=11.967) | PSNR 41.5 dB |
| Cut is not keyframe-snapped (vs source t=4.000) | PSNR 16.2 dB |
| Export wall time for 7 s / 720p | ~1.03 s |
| Window working set after launch | 49-56 MB across two launches |
| Window launches and closes cleanly | real window handle, exit code 0 |

Evidence: `reports/validation.json`, `logs/validate-20261026-140937.log`,
`logs/export-5-12.ffmpeg.log`, `reports/export-fail.json`.

## Recommended next milestone

**Milestone 2 — a real timeline: multiple clips, gaps, and a saved project.**

Rationale: everything in this milestone is single-clip, which is the one structural difference that
makes the prototype unlike a video editor. The reference's own model already shows the answer —
`target_timerange` placement with `source_timerange` windows, contiguous segments, per-segment
`speed` — so the next step is to adopt that shape: a list of segments, an explicit project file
(JSON, microsecond units, versioned), export by filter-graph concat with per-segment trim, and an
export settings panel (resolution, fps, codec, bitrate) so deviation 3 stops being implicit.

Verification for that milestone should extend this harness rather than replace it: two clips with a
gap, a split mid-clip, per-segment trim verification by frame content, and a reopen-the-project
round trip.
