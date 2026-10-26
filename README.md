# REA Video Trim — Mission 001 proof of concept

A minimal Windows desktop video editor: **import → preview → trim → export**, implemented
independently. It is not CapCut and shares no code, assets or branding with it; it reproduces one
reviewed workflow and stops there.

Status: builds, runs, and exports a verified frame-accurate trim. The automated validation passes
23 of 23 checks (see `reports/validation.json`).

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
media/                generated test clip and exported results
tests/validate.ps1    automated end-to-end validation
reports/              validation JSON, extracted frames, reference frames
logs/                 FFmpeg and validation logs
analysis/             read-only CapCut evidence + REA evidence
docs/                 environment report, investigation, parity, limitations, REA report
```

## Documentation

- [docs/environment-report.md](docs/environment-report.md) — Phase 1 audit: REA, CapCut, toolchain.
- [docs/capcut-workflow-investigation.md](docs/capcut-workflow-investigation.md) — Phase 2: what was
  observed about the reference workflow, and what was not.
- [docs/rea-investigation-report.md](docs/rea-investigation-report.md) — how REA was used and what it
  did and did not establish.
- [docs/parity.md](docs/parity.md) — feature-by-feature comparison, deviations, confirmed
  limitations, recommended next milestone.

## Cleanup

This application writes nothing outside the project directory except an opt-in file you choose in
the Export dialog. It has no installer, no service, no autostart entry, no registry writes and no
network access. Deleting the project folder removes it completely.
