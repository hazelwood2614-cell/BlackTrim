# Audio-Driven "Zero-Timeline" Assembly Architecture

## Product direction

REA Studio remains a local Windows editor and keeps its existing timeline, preview, FFmpeg render,
and project model. The primary creation flow is extended: a creator can provide a narration file and
its transcript timing, then receive a reviewable assembly plan containing scene blocks, markers,
asset requests, and suggested layouts. The timeline is the editable result of that plan, not a
requirement for creating the first cut.

"Zero-timeline" means *zero manual placement for the first draft*. It does not remove the timeline
or silently overwrite a user's edits.

## Deployment target — Web API first

The primary product delivery target is now a browser application: a client-side browser UI backed by
a Web API. The existing WinForms application is preserved as a local-engine/reference host during the
migration; it is not the new product boundary and is not to be rewritten as part of this architecture
change.

```
Browser client (SPA) ── HTTPS / WebSocket ──► Web API ──► application services
      │                                           │             ├─ assembly core
      │                                           │             ├─ project/asset services
      │                                           │             ├─ job orchestration
      │                                           │             └─ provider adapters
      │                                           ▼
      └──── future Tauri/Electron shell ──► same API contracts / local service mode
```

- **Browser client:** owns presentation, transient interaction state, upload/download flows, and
  rendering of API DTOs. It does not embed provider credentials, FFmpeg command construction, or
  persistence rules.
- **Web API:** owns authentication/authorization when enabled, project/asset access control,
  validation, job creation, cancellation, progress events, and stable versioned contracts.
- **Application core:** is framework-independent business logic: narration segmentation, assembly
  planning, matching, layout selection, and audio automation. It is callable by the API, a local CLI,
  or the current desktop reference adapter.
- **Infrastructure adapters:** provide filesystem/object storage, database persistence, FFmpeg work,
  Gemini/ElevenLabs calls, and external editor bridges. They depend inward on core contracts, never
  vice versa.

The web client should communicate through generated or hand-maintained TypeScript contracts derived
from a versioned OpenAPI surface. Long-running probes, preview preparation, and exports use jobs:
`POST` creates a job, `GET` reads durable state, and a WebSocket or server-sent event stream reports
progress. This makes browser UI, Tauri, Electron, and future native shells interchangeable clients.

### Step 3 contract baseline

`web_api/app/domain.py` is the authoritative Pydantic contract source for the first Web API module.
FastAPI publishes it through `/openapi.json`, while `web_api/export_contracts.py` exports the matching
JSON Schema document for non-Python clients. The initial routes are `POST /api/v1/jobs/voiceover/parse`,
`GET /api/v1/jobs/voiceover/{job_id}`, and `GET /api/v1/jobs/voiceover/{job_id}/stream`. Job records
are persisted in SQLite; the worker re-queues unfinished records on service startup and SSE polls
that durable state rather than an in-memory progress object.

### Desktop-container compatibility

Tauri/Electron packaging must bundle the compiled browser client unchanged. It may connect to a
remote API or start the same API in a loopback/local-service mode. Platform-specific code is limited
to a thin host bridge for file-picking, secure token storage, native notifications, and local process
launching. No timeline or assembly business rule may be duplicated in a desktop shell.

### Incremental migration rule

New automation work is introduced as API/core modules first. The current C# UI may consume them only
through the same contracts as the browser client. Existing FFmpeg rendering can initially sit behind
a local API worker/adapter; choosing the production API framework, client framework, authentication,
and hosted storage is a separate approved implementation decision.

## Existing integration seams

| Existing area | Responsibility today | Assembly integration boundary |
| --- | --- | --- |
| `Timeline/ProjectModels.cs`, `TimelineSession`, `TimelineEditor` | Validated, undoable timeline document changes | An internal adapter applies an approved `AssemblyPlan` as ordinary session commands. |
| `Timeline/ProjectStore.cs` and `ProjectSerialization.cs` | Project persistence | The plan is stored as separate, versioned automation metadata; a `.reaproj` remains independently loadable. |
| `Ui/WorkspaceForm.cs`, `Ui/TimelineCanvas.cs` | Human editing and review | A future Assembly panel displays scene blocks and requests; it does not parse audio or call AI providers. |
| `MediaPipelineService.cs`, waveform/thumbnail caches | Local probing and visual media analysis | Asset adapters supply normalized media facts and candidate paths. |
| `Rendering/LivePreview.cs`, `SequenceExporter.cs`, `ExportEngine.cs` | Preview and deterministic FFmpeg output | They consume the normal timeline only. They must not know about Gemini, ElevenLabs, or prompt generation. |

## Module boundaries

```
provider exports / local files
          │
          ▼
  Ingestion adapters ──► normalized JSON artifacts ──► deterministic assembly core
  (ElevenLabs, Gemini,       (owned by the project)       ├─ cue segmentation
   local transcription)                                    ├─ entity/keyword requests
                                                            ├─ asset match candidates
                                                            └─ layout recommendations
                                                                         │
                                                                         ▼
                                           AssemblyPlan (reviewable, versioned, provider-neutral)
                                                                         │
                                               ┌─────────────────────────┴─────────────────────────┐
                                               ▼                                                   ▼
                                  Internal C# timeline adapter                         Future OpenCut/API adapter
                                  (`TimelineSession` commands)                       (same plan, different bridge)
```

The deterministic core has no WinForms, FFmpeg, provider SDK, or external-editor dependency. Provider
adapters may run locally, as a separate web service, or in a future desktop host. They must emit the
same normalized artifacts and provenance information.

## Provider-neutral contracts

### Voiceover manifest

The initial contract is represented by `automation/voiceover_parser/contracts.ts` and the matching
Python reference implementation. It accepts an MP3 or WAV source path/URI and supplied sentence or
word timing. ElevenLabs word/sentence alignment is an adapter input, not a hard dependency.

```json
{
  "version": 1,
  "voiceover_path": "narration/episode-01.mp3",
  "transcript": {
    "sentences": [
      { "start_ms": 0, "end_ms": 3200, "text": "The city was built around a vanished river." }
    ]
  },
  "segmentation": { "silence_gap_ms": 650, "max_scene_duration_ms": 9000 }
}
```

`SceneBlock` output contains precise inclusive/exclusive millisecond timing, source sentence indices,
display text, and timeline markers. It retains every sentence boundary while grouping neighbouring
sentences only up to the configured scene duration. A silence gap always starts a new scene.

### Script and asset requests

The next module takes `SceneBlock` text and emits an `AssetRequest`, not a concrete media file:

```json
{
  "scene_id": "scene-003",
  "keywords": ["river", "city", "map"],
  "entities": [{ "text": "Alexandria", "type": "place", "confidence": 0.88 }],
  "generation_prompt": "Cinematic archival map of Alexandria beside a dry riverbed",
  "preferred_layouts": ["ken_burns", "picture_in_picture"]
}
```

Gemini is one possible extraction adapter. Local rules or another LLM can produce the identical
schema. Asset matching maps requests to local files first; generated assets remain candidate records
with provenance, rights information, and an explicit approval state. No provider asset is put on a
timeline automatically without that approval.

## Planned assembly features

1. **Voiceover and cue ingestion (initial reference implementation)** — validates timing metadata,
   splits scene blocks on sentence-safe boundaries and pauses, and creates review markers.
2. **Contextual matching** — provider-neutral entity/theme extraction, local asset index matching,
   and prompts for Veo, Runway, Kling, Pika, Dreamina, Canva, or another generator. The core saves
   requests rather than credentials or vendor responses.
3. **Layout presets** — declarative `ken_burns`, `picture_in_picture`, and `split_screen` presets.
   The internal adapter translates only supported presets into existing clip transforms.
4. **Audio automation** — a separate `AudioAutomationPlan` represents narration spans, music ducking
   level/release, and scene-boundary SFX requests. It is evaluated into existing volume/fade data and
   FFmpeg filters by an adapter; render code remains provider-agnostic.
5. **Formats and style** — an approved plan carries 16:9/9:16 canvas and documentary style tokens
   (lower-third/text-overlay requests). Text generation/rendering is a later module; no unsupported
   overlay control is exposed prematurely.

## Data ownership and safety

- Project files store relative local paths where possible. Provider keys, raw API responses, and
  unapproved external URLs are never serialized into `.reaproj`.
- Each artifact records `schema_version`, producing adapter, creation time, and input hashes so an
  assembly can be reproduced or explained.
- Plans are immutable inputs to an apply operation. Applying creates normal undoable timeline edits;
  changing the narration creates a new plan rather than mutating the previous one.
- The first local implementation accepts timing metadata. Raw WAV silence analysis and FFmpeg-backed
  MP3 waveform analysis will be adapters added behind this contract, never UI-thread operations.

## Delivery sequence

1. Validate the standalone voiceover parser with supplied ElevenLabs-style sentence/word JSON.
2. Add C# `AssemblyPlan` DTOs and a read-only scene review panel; do not modify rendering yet.
3. Add a local-asset matching adapter and human approval states.
4. Add the internal `AssemblyPlan` → `TimelineSession` adapter with undo/redo tests.
5. Add audio ducking/SFX plan translation and preview/export parity tests.
6. Add vertical/horizontal canvas-plan switching and only then introduce visual style/overlay support.

## Verification requirements

- Parser tests cover sentence timing, word-only fallback, silence segmentation, invalid/corrupt
  metadata, and deterministic IDs.
- Adapter tests prove an approved plan yields regular validated timeline edits and one undo step.
- Preview/export tests compare the adapter-produced timeline with a manually equivalent timeline.
- Provider adapters are integration-tested with recorded, scrubbed fixtures; no live API call is
  needed for core or desktop test runs.
