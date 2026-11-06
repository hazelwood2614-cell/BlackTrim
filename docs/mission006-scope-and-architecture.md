# Mission 006: Advanced Editing and Export Pipeline

## Purpose and baseline

Mission 006 extends the completed Mission 005 timeline, inspector, waveform, snapping, preview, and FFmpeg export foundations. The work must preserve the WinForms workspace, existing `.reatl` project compatibility, preview/export parity, audio synchronization, and the established playback-performance baseline. Each phase is independently reviewable; do not expose an editing control until its timeline model, undo/redo behavior, preview behavior, export behavior, and persistence contract are defined.

## Architectural principles

- Keep `ProjectModels`, `TimelineEditor`, `SequenceEvaluator`, `TimelineCanvas`, `WorkspaceForm`, and the existing render-plan/FFmpeg paths as the authoritative layers. Avoid parallel state held only by controls.
- Express media time in existing microsecond/rational-frame-rate units. Convert pixels to timeline time only at interaction boundaries.
- Model edits as explicit undoable commands. A single user gesture that affects several clips is one atomic history entry.
- Generate expensive visual or media-derived data off the UI thread, use bounded work, support cancellation, and invalidate the canvas only when cached state changes.
- New serialized fields require defaults that faithfully load existing projects. Unknown or absent optional fields must not alter legacy clip behavior.
- Preview and export must share the same evaluated clip state and filter semantics. Tests must compare real output, not merely control values or command text.

## Phase 1 — Multi-clip editing

### Scope

- Add additive/toggle selection and a visible primary-selection state without breaking single-clip selection.
- Support group movement across tracks, preserving each member's relative timeline offset and track relationship.
- Support a multi-track split at the playhead for all selected clips intersecting it; clips outside the playhead remain unchanged.

### Data and interaction model

- Keep a transient `TimelineSelection` set keyed by stable clip identity plus an optional primary clip. It is UI/editor state, not a new project serialization requirement.
- Introduce grouped move and grouped split editor commands that capture before/after clip placements, source in-points, and durations for one atomic undo/redo transaction.
- Reuse `SnapEngine` against the group envelope. Apply a selected snap delta uniformly, then reject or clearly resolve invalid negative positions and overlap policies according to the existing editor rules.
- Extend canvas hit testing and accessibility names for shift/control selection, selected outlines, group drag ghosts, and split feedback. Do not rely on stale pixel coordinates.

### Verification

- Unit coverage for selection toggling, group movement, cross-track relationships, snap deltas, split timing, undo/redo, save/reload, and legacy single-clip behavior.
- Focused GUI coverage at multiple zoom levels and after horizontal scroll; demonstrate that one undo reverses an entire grouped action.

## Phase 2 — Clip speed and time remapping

### Scope

- Add constant per-clip speed factors for slow motion and fast forward first. Variable-rate/keyframed remapping is explicitly deferred unless separately authorized.
- Provide pitch-preserving audio for supported rates through FFmpeg `atempo` chaining, with documented bounds and a clear disabled/error state for unsupported source audio.

### Data and render model

- Add a persisted optional clip speed field with a default of `1.0`. Validate finite positive values and define supported bounds before exposing the control.
- Preserve timeline duration/source-duration invariants explicitly: a speed edit changes the relationship between source time and timeline time, and trims/splits must map through that relationship deterministically.
- Add shared speed mapping helpers used by timeline thumbnails, waveform sampling, preview seek, sequence evaluation, and FFmpeg filter construction.
- Build video presentation timestamps with FFmpeg `setpts`; construct audio tempo filters as a bounded chain of `atempo` stages so the preview/export contract is testable.

### Verification

- Test defaults, invalid input, trim/split at non-1x speed, undo/redo, save/reload, source-time mapping, and rational frame rounding.
- Validate preview/export duration, frame alignment, and audio pitch/tempo for representative slow and fast rates. Record performance impact and fallback behavior.

## Phase 3 — Advanced audio controls

### Scope

- Add per-clip gain, stereo pan, and editable fade-in/fade-out handles for audio-bearing clips.
- Keep controls disabled or hidden for clips with no usable audio; do not imply unsupported audio editing.

### Data and render model

- Add optional clip-audio properties: gain in dB, pan in a normalized range, and fade durations in timeline microseconds. Defaults are neutral gain, centered pan, and zero-length fades.
- Constrain fades to the effective clip duration, expose the same constraints in inspector controls and canvas handles, and make drag updates previewable but commit as one undoable command.
- Use a shared audio-filter builder for preview/export. Gain, balance/pan, and sample-accurate envelopes must compose predictably with existing mute, trim, speed, and mix behavior.
- Reuse waveform peak caches for display only; audio processing must operate on decoded source audio, not waveform data.

### Verification

- Cover property validation, fade clamping, handles at different zoom levels, group/selection interactions, undo/redo, and legacy project defaults.
- Inspect exported audio with FFmpeg/FFprobe and signal-level fixtures for gain, left/right balance, fade envelopes, mute, mixed tracks, and preview/export parity.

## Phase 4 — Production export engine

### Scope

- Introduce explicit export profiles for 1080p and 4K, hardware-encoder capability probing for NVENC, QSV, and AMF, background job progress, and user cancellation.
- Keep software encoding as the reliable fallback. Probe capabilities without assuming an installed encoder is usable on the current media or driver.

### Data and job model

- Define `ExportProfile`, `EncoderCapability`, `ExportRequest`, `ExportProgress`, and `ExportJob` contracts. A job has immutable request settings and observable queued/running/completed/cancelled/failed states.
- Keep profile selection separate from project data unless a later requirement explicitly asks to persist export preferences.
- Run FFmpeg in a background process with redirected machine-readable progress, cancellation via graceful termination followed by bounded cleanup, and clear partial-output handling.
- Probe encoders using the installed FFmpeg binary and a bounded disposable encode. Cache probe results by FFmpeg version/driver context, surface precise fallback reasons, and never claim hardware acceleration when software fallback is active.

### Verification

- Unit and integration coverage for profile validation, capability parsing, fallback selection, progress monotonicity, cancellation, cleanup, error reporting, and concurrent-job policy.
- Export real fixtures in 1080p and, where resources permit, 4K; validate codecs, dimensions, duration, audio, decodability, and preview/export parity.
- Capture UI evidence for queued, active, cancelled, failed, hardware-selected, and software-fallback states. Measure responsiveness while an export job runs.

## Delivery order and acceptance gates

1. Establish a baseline for existing project loading, edit commands, audio behavior, and export output.
2. Implement and accept Phase 1 before introducing speed-dependent timing.
3. Implement Phase 2 shared time mapping and validate parity before modifying audio controls.
4. Implement Phase 3 through the common audio filter path, then validate mixed-track behavior.
5. Implement Phase 4 only after rendering semantics are stable; execute full product, desktop, and GUI regression after each accepted phase.

Completion requires clean Release builds, focused phase tests, unchanged legacy-project loading, reproducible UI evidence, and explicit PASS/FAIL/BLOCKED reporting. This roadmap authorizes no implementation by itself; each phase requires review before code changes begin.
