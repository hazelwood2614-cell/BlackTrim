# Mission 005: Advanced timeline and playback

## Purpose and baseline

Improve timeline editing and playback while preserving the existing WinForms workspace, project compatibility, preview/export parity, and Mission 004A playback performance. Mission 004B already has a playback pipeline, background waveform cache, snapping engine, and an inspector; this roadmap extends and validates those foundations rather than assuming they are absent.

## Workstreams

### Playback clock and synchronization

- Audit `WorkspaceForm`, `LivePreview`, `SequencePlayer`, and audio playback to identify the authoritative clock, frame presentation and seek behavior. Establish reproducible baselines before changing timing.
- Drive the displayed playhead and timecode from the actual playback position, mapping timestamps to canvas frames through the existing rational frame-rate math. Avoid accumulated timer drift, stale frames after seeks, and UI-thread decoding.
- Verify start, pause, resume, seek, gaps, end-of-sequence, mixed frame rates and audio sync. Investigate the previously reported flickering playback time as part of this work, with visual evidence.

### Multi-track waveform rendering

- Review `TimelineWaveformCache` and its FFmpeg extraction path; retain genuine source-derived peaks and improve coverage for multiple audio tracks and clips.
- Cache peaks by media identity and relevant stream information, generate them off the UI thread with bounded concurrency, and invalidate when the source changes. Show a placeholder while work is pending and release resources on close.
- Map displayed peaks to each clip's source in-point and duration, including splits and trims. Validate zoom, scrolling, long files, missing media, cancellation and responsiveness during playback.

### Snapping and magnetism

- Extend `SnapEngine` and the timeline interaction layer for clip edges, playhead and scrubbing guides where appropriate. Keep thresholds in screen pixels so behavior remains consistent at different zoom levels.
- Display the active target clearly, preserve the existing snap toggle and temporary bypass, and define deterministic tie-breaking. Test moves and trims across tracks, boundaries, scroll positions and undo/redo.

### Clip transform inspector

- Design scale, opacity and rotation controls with clear units, defaults, validation and undo/redo. Inspect the existing project model and render graph before choosing a representation.
- Any new persisted properties require an explicit compatibility and migration design for existing `.reatl` files. Apply identical transform semantics to preview and export, including alpha, rotation bounds and aspect fitting. Do not present controls as functional until both paths support them.
- Test default values, invalid inputs, undo/redo, save/reload, and preview/export pixel parity across multiple layers.

## Suggested delivery order and acceptance

1. Measure playback and waveform baselines and reproduce the timecode flicker.
2. Improve clock synchronization and verify playback and audio alignment.
3. Improve waveform generation and display, then snapping and guides.
4. Specify transform persistence and rendering, implement the inspector, and verify parity.
5. Run focused editing, compatibility, playback and rendering regression checks; capture genuine UI evidence and compare performance against the recorded baseline.

This document is a roadmap, not an implementation or a claim that these behaviors have been validated. Confirm scope and acceptance thresholds before implementing each workstream.
