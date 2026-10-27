# Milestone C — the editing workspace

The application is now one window with four regions around a shared timeline: a media library, a
program monitor, an inspector and a multitrack timeline, under an application toolbar. The layout is
resizable, the theme is dark, and every edit still goes through the Milestone A engine — the workspace
adds no editing rules of its own.

![workspace](workspace/ws-15-window-default.png)

## What was built

| region | what it does | engine behind it |
| --- | --- | --- |
| toolbar | new / open / save, import, undo / redo, split, delete, export | `ProjectStore`, `TimelineSession`, `TimelineEditor`, `SequenceExporter` |
| media library | imported assets with duration, resolution, fps and an availability dot; poster frame of the selection; **Add to timeline** | `MediaProbe`, `FrameSource` |
| program monitor | one composited frame at the playhead, letterboxed to the canvas, toolbar of transport buttons, timecode | `SequenceEvaluator`, `TimelinePreview` |
| inspector | clip start / in-point / length fields, track mute and hide switches, project summary, history depth | `TimelineEditor` (`MoveClip`, `TrimClipStart`, `TrimClipEnd`, `SetTrackFlags`) |
| timeline | ruler, per-track headers with mute/hide chips, clip blocks with trim handles, drag to move, drag edges to trim, snap, zoom, undo | `TimelineEditor`, `SnapEngine`, `TimelineSession` |
| status bar | last action with a pass/warning/error colour, plus zoom, clip count, duration and playhead | — |

Interaction details worth stating plainly:

* **Drag to move, drag an edge to trim.** A press within 7 px of a clip edge starts a trim; anywhere
  else starts a move. Nothing is written to the document until the mouse is released, and a drag that
  ends on the value the clip already has records no history entry.
* **Playhead.** Clicking the ruler or an empty part of a track seeks. Space plays and pauses, Home and
  End jump to the ends, the arrow keys step one frame at the project's rational frame rate.
* **Snapping.** On by default; snapping to clip edges, clip ends and the playhead inside a few pixels,
  temporarily defeated by holding Alt.
* **Fit.** The view follows the sequence: it re-fits after an edit and when the window is resized.
  A manual zoom (Ctrl+wheel) or scroll takes over and stops the automatic re-fit; the **Fit** button
  resumes it.
* **Preview.** The monitor decodes the top visible layer at the playhead and letterboxes it into the
  canvas, so a 480x640 source on a 1920x1080 canvas shows with black bars exactly as the exporter
  draws it. Gaps show black. Unlike the exporter, the monitor does not composite lower layers when a
  higher one has an alpha channel — see *Limitations*.

## Files

Added:

```
src/ReaVideoTrim/Ui/UiTheme.cs          palette, fonts, flat toolbar buttons
src/ReaVideoTrim/Ui/WorkspaceForm.cs    the workspace window: layout, commands, playback, export
src/ReaVideoTrim/Ui/TimelineCanvas.cs   ruler, tracks, clips, trim handles, snap, zoom, playhead
src/ReaVideoTrim/Ui/PreviewMonitor.cs   the program monitor
src/ReaVideoTrim/Ui/TimelinePreview.cs  frame decode for the monitor
src/ReaVideoTrim/Ui/MiniToggle.cs       the inspector's track switches
tools/workspace-visual/*.ps1            the window-driven acceptance phases
tools/DesktopTools.psm1                 screen capture, input and UI Automation interface
tools/WindowsDesktopControl/            the input + capture tool (C#)
tools/uia-probe/                        the UI Automation probe (C#)
tools/TestApp/                          the disposable target the health check drives
tools/Test-DesktopControlHealth.ps1     eight-check, non-destructive self-test
tools/TOOLS.md                          how to call the tools and read their results
tests/milestone-c.ps1                   the full acceptance run
```

Modified:

```
src/ReaVideoTrim/Program.cs             --workspace <project.reatl> [media ...] launch mode
src/ReaVideoTrim/MainForm.cs            an "Editing workspace..." button
src/ReaVideoTrim/Timeline/ProjectModels.cs   MediaAsset.ToString for accessibility and logs
```

The Milestone A and B engines (`TimelineEditor`, `SequenceEvaluator`, `RenderPlan`,
`SequenceExporter`, `ProjectStore`, `EditHistory`) are unchanged apart from the `ToString` above.

## Acceptance run

```
powershell -NoProfile -ExecutionPolicy Bypass -File tests\milestone-c.ps1
```

It builds first (so a stale binary cannot pass), runs the desktop-control health check, then drives
the real window through four phases with Windows `SendInput` and UI Automation, capturing the desktop
with Desktop Duplication at each step:

1. **Phase A** — launch empty, import three files through the actual *Import media...* dialog (paths
   typed with real keystrokes), place `seqA` and `seqB` sequentially on V1 and `seqC` on V2, save.
2. **Phase B** — reopen the file (history starts empty), play and confirm the transport advanced and
   the monitor changed, move `seqC` with a drag, trim the end of the last V1 clip with an edge drag,
   split at the playhead, undo twice, redo twice, save, then export through the real Save dialog.
3. **Phase C** — seek to 1.0 / 4.0 / 7.0 / 10.5 / 0.0 s and capture the monitor each time.
4. **Resize** — drag the window corner to 1200x740 and 1680x1028, capture both, and check that every
   panel survives the smallest size.
5. **Validate** — `ffprobe` the export (H.264 1920x1080 30 fps, 367 frames, 12.233 s; AAC 48 kHz
   stereo, 575 frames) and decode the whole file with ffmpeg to prove it is not merely
   header-readable.

Latest run: **7 of 7 steps passed** (`reports/milestone-c.json`, stamp `20261026-203855`). The
regression suites over the same binary passed as well: 235 timeline checks, 39 sequence checks, 23
mission-001 checks and 11 GUI checks, none failed.

The run writes `reports/milestone-c.json`, `logs/milestone-c-<stamp>.log`, the screenshots in
`docs/workspace/` and the demonstration export to `samples/demo/`.

### Evidence

| file | shows |
| --- | --- |
| `docs/workspace/ws-02-empty.png` | the empty workspace: panels, empty timeline, hint |
| `docs/workspace/ws-03a-import-dialog-*.png` | the real import dialog with a typed path |
| `docs/workspace/ws-03-imported.png` | three assets in the library with metadata |
| `docs/workspace/ws-04-three-clips.png` | two tracks, three clips, fitted view |
| `docs/workspace/ws-05-reloaded.png` | the saved project reopened |
| `docs/workspace/ws-06-playing.png` | playback with the transport running |
| `docs/workspace/ws-07-moved.png` | `seqC` moved right by a drag |
| `docs/workspace/ws-08-trimmed.png` | the end of the last V1 clip trimmed |
| `docs/workspace/ws-09-split.png` | the split, four clips in total |
| `docs/workspace/ws-10-undone.png`, `ws-11-redone.png` | undo and redo states |
| `docs/workspace/ws-12-exported.png` | the export finished, status bar reporting frames and size |
| `docs/workspace/ws-13-seek-*.png` | the monitor at 1, 4, 7 and 10.5 s |
| `docs/workspace/ws-15-window-{small,wide,default}.png` | 1200x740, 1680x1028 and 1460x900 |
| `samples/demo/milestone-C-workspace-demo.mp4` | the exported multitrack sequence (1920x1080, 30 fps, 12.233 s, 367 frames) |

`reports/milestone-c/export-t1s.png`, `-t7s.png` and `-t11s.png` are frames decoded from that export:
red `seqA` alone at 1 s, then blue `seqB` with the green portrait `seqC` letterboxed on top at 7 s and
11 s. The burnt-in frame counters differ between them, so the frames are distinct.

## Bugs found and fixed while building this

Everything below was found by looking at the running window, not by reading the code:

1. **Fixed-width buttons clipped their own labels** — "Add to timeline" rendered as "Add to",
   "Fit" as "F". Sizing is now content-driven with the explicit width used as a minimum.
2. **Media rows overlapped** — setting the list's font after `ItemHeight` let WinForms re-derive the
   row height, so the two text lines of each row spilled into the next one.
3. **Inspector fields were white** — `NumericUpDown` draws system-themed spin buttons that cannot be
   recoloured; replaced with dark text fields that are parsed and clamped on apply.
4. **Track header text was painted over** — the clip count was drawn underneath the mute/hide chips
   and read as "lip(s)".
5. **The monitor never showed a frame** — the constructor asked for a frame before the window had a
   handle; the continuation could not post the bitmap back and left the in-flight flag set, so no
   frame was ever decoded for the rest of the session. The first request now happens once the window
   is shown, and a failed decode reports itself instead of stalling.
6. **Totals went stale** — the transport and status bar kept the duration from before an edit; every
   edit path now refreshes them.
7. **The last pixel column of a clip was dead** — `Rectangle.Contains` excludes the right edge, so
   pressing exactly on a clip's end started a scrub instead of a trim. The hit box is now inclusive.
8. **No-op trims entered the undo history** — a trim that ends on the existing value is now skipped
   instead of costing the user an extra Ctrl+Z.
9. **The timeline did not re-fit when the window shrank**, leaving the end of the sequence off screen
   with no scrollbar to reach it.
10. **A reloaded project left the media bin unselected**, so the poster was blank and *Add to
    timeline* was disabled until a row was clicked.
11. **Clip names ran under the duration label** on narrow clips; they are now ellipsised into the
    space the duration is not using.

Two harness bugs were also fixed in the desktop tooling, because they blocked verification rather
than the application: `wdc launch` swallowed `--`-prefixed application arguments as its own options
(so the workspace kept starting as the old window), and the PowerShell wrapper appended `--json`
after a passthrough separator (so the tool's result became unparseable).

## Limitations

* The monitor previews the **top visible layer**; it does not composite lower layers through alpha.
  The exporter does, and `ProjectPreviewForm` renders that true composite. Compositing in the
  monitor needs an alpha-capable overlay path that this milestone did not add.
* The timeline has **no scrollbar**. It fits the sequence by default, and wheel/pan zoom works, but a
  zoomed-in view cannot be scrolled with a visible control.
* Audio is not played back. The project preview from Milestone B is silent too; audio correctness is
  verified in the export instead.
* The inspector edits start, in-point and length; opacity, blend modes and per-clip effects are not
  exposed because the document schema does not have them.
* Undo history is not written to the project file: a reloaded project starts with an empty history.
* Windows UI Automation does not list owned common dialogs as root children, so the acceptance
  harness attaches to them by handle (`--hwnd`). That is a harness concern, not an application one.
