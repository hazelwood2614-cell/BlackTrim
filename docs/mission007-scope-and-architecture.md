# Mission 007 — Productization, UX Polish, Project Persistence & v1.0 Packaging

## Purpose

Mission 007 turns the existing editing workspace into a dependable local desktop product. It adds
durable project persistence, predictable keyboard interaction, discoverable timeline actions, and a
repeatable Windows release package. Existing editing, preview, audio, and FFmpeg render behavior
remain the product baseline; this mission must integrate with those systems rather than replace them.

## Product-direction amendment — Audio-Driven Assembly

The product now also targets documentary, lore-building, and narrative workflows where narration is
the source of the first cut. The editor remains the local, human-reviewable destination; a new,
provider-neutral automation layer will prepare scene blocks, markers, asset requests, and assembly
plans from voiceover timing and script metadata. It is explicitly decoupled from WinForms and the
render graph so the same plan can later drive a web client or an external-editor adapter. The detailed
module contract and staged integration plan live in
[audio-driven-zero-timeline-architecture.md](audio-driven-zero-timeline-architecture.md).

This amendment does not replace the Phase 1 persistence work in progress. It establishes the
architecture that future approved phases will use to persist and apply an assembly plan safely.

### Web-first delivery amendment

The primary delivery target is a client-side browser UI backed by a versioned Web API. The current
WinForms product remains a preserved local-engine/reference host during transition, while new
automation is designed as framework-independent application services behind API contracts. A future
Tauri or Electron package must carry the browser client unchanged and use those same contracts,
optionally against a local loopback API. This prevents desktop-container code from becoming a second
implementation of project, timeline, render, or provider logic. The deployment topology, job/progress
contract guidance, and adapter rules are specified in the audio-driven architecture document.

## Guiding constraints

- Preserve existing `.reatl` loading support. A Mission 007 project must never make a previously
  saved project unreadable.
- Keep edits model-first: UI commands apply through `TimelineSession` / `TimelineEditor`, which
  preserves validation and undo/redo semantics.
- Keep filesystem and FFmpeg work off the UI thread. UI status and autosave notifications must be
  posted back safely.
- Do not add cloud storage, collaboration, a new rendering graph, or unrelated editing features.
- Every phase must leave the release build warning-free and the timeline core suite green.

## Phase 1 — Project serialization and persistence

### Goal

Introduce `.reaproj` as the user-facing, durable project envelope while retaining `.reatl` as the
underlying compatible timeline representation during migration.

### Data model and storage

- Define a versioned `.reaproj` document with project metadata, the timeline payload, saved UI
  workspace state, and an asset-link table.
- Store asset paths relative to the project directory where possible; preserve absolute paths only
  when a relative link cannot be formed. Resolve links relative to the loaded project, then report
  missing/offline assets without mutating the document.
- Keep schema migrations explicit and one-way. Unknown newer schema versions must fail with a clear
  message rather than being rewritten.
- Use transactional writes: serialize to a sibling temporary file, validate/re-read it, then replace
  the destination while retaining the established backup behavior.

### User workflows

- Implement New, Open, Save, Save As, and dirty-state prompting for `.reaproj` projects.
- Preserve a non-destructive import/open flow for existing `.reatl` files and offer an explicit
  Save As path to `.reaproj`.
- Add debounced autosave to a per-user recovery location. Recovery files are separate from the
  user-selected project and must show their source/timestamp before being restored.

### Verification

- Cover relative-link resolution, missing assets, legacy load compatibility, schema refusal,
  transactional failure handling, autosave debounce, and recovery discovery in core tests.
- Add a focused UI verification for save/open/dirty prompts using a disposable fixture project.

## Phase 2 — Ergonomics and hotkey engine

### Goal

Provide editor-standard keyboard control without stealing text entry, numeric editing, or file-dialog
keystrokes.

### Input architecture

- Add a single workspace command router, evaluated before control-specific key handling only when
  the focused control is not an editable field, combo box, file dialog, or modal window.
- Map Space to play/pause; J/K/L to reverse, stop, and forward shuttle/scrub behavior; Ctrl+Z and
  Ctrl+Y to session history; S to split; Delete/Backspace to the selected deletion behavior; and
  timeline zoom hotkeys to the existing zoom model.
- Commands resolve their enabled state from the same selection, playback, and session state used by
  toolbar controls. Menu labels, tooltips, and disabled state must match the active shortcut.
- Key repeat is bounded so held shuttle/zoom input cannot flood rendering or create repeated undo
  entries.

### Verification

- Core tests cover command routing, selection/no-selection behavior, undo grouping, and text-input
  bypass behavior.
- Desktop checks prove the primary hotkeys affect the real workspace state and do not activate while
  an inspector text field is being edited.

## Phase 3 — Timeline context menus and track polish

### Goal

Make clip and track actions discoverable while improving track-level readability and state feedback.

### Context menus

- Hit-test timeline right-clicks into clip, track-header, and empty-canvas targets before displaying
  a `ContextMenuStrip`.
- Clip actions: Split at Playhead, Ripple Delete, Delete, and relevant Audio Properties. Actions
  operate on the current multi-selection when applicable and use one undoable session command.
- Track-header actions: Mute, Solo, Lock, Split at Playhead, Ripple Delete where valid, and Audio
  Properties for audio tracks. Unsupported actions remain absent or disabled with an explanation;
  they must not imply features the model cannot perform.
- Context invocation selects the target only when that is necessary for a clear command outcome; it
  must not silently discard an existing multi-selection.

### Track presentation

- Render stable mute/solo/lock state indicators, track kind, readable names, selection/hover state,
  and clear locked-track feedback.
- Maintain visual scrolling, snapping, trim/fade handles, waveforms, thumbnails, and hit testing at
  all supported zoom levels.

### Verification

- Test hit-target classification, command visibility/enabled rules, model mutations, undo/redo, and
  locked-track refusal.
- Add GUI checks for opening each menu and exercising a supported clip and track action.

## Phase 4 — Production bootstrap and release installer

### Goal

Ship a locally installable Windows v1.0 build with clear startup diagnostics and a validated media
toolchain.

### Packaging

- Add a reproducible installer definition (Inno Setup by default; MSI only if deployment constraints
  require it) that installs the signed/packaged application payload, FFmpeg/FFprobe, default assets,
  uninstall metadata, and a Start-menu shortcut.
- Validate bundled FFmpeg and FFprobe by executable path, version probe, and minimum required
  codecs/encoders. Runtime discovery must prefer the bundled tools, then retain the existing explicit
  diagnostic path when validation fails.
- Add an original application icon asset and embed it in the executable and installer. Do not use
  proprietary editor artwork.
- Introduce a short startup bootstrap/splash status that reports initialization stages and surfaces
  actionable diagnostics only if a required component fails.

### Verification

- Add packaging validation that builds the installer when the packaging tool is available, otherwise
  reports `BLOCKED` rather than passing.
- Exercise a clean install/smoke launch in an isolated directory, validate bundled FFmpeg discovery,
  create/open a project, and uninstall without removing user projects.

## Acceptance gate

Mission 007 is ready for release review only when the release build has zero errors and warnings,
the core timeline suite passes, project compatibility and recovery checks pass, focused desktop
acceptance is captured from the actual app, and the installer validation status is honestly recorded
as PASS or BLOCKED. A final release commit and `v1.0` tag require separate authorization.
